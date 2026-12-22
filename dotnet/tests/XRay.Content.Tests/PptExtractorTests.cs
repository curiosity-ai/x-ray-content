using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// The legacy PowerPoint reader against presentations written here record by record from [MS-PPT]: where the text of a
/// placeholder is held, which slides are live and in what order, and which slide a notes page belongs to.
/// </summary>
public class PptExtractorTests
{
    private const uint TitleText = 0, BodyText = 1, NotesText = 2, OtherText = 4;
    private const uint NotesMaster = 0x80000000;

    // ── records ────────────────────────────────────────────────────────────────

    private static byte[] Rec(int type, int version, int instance, params byte[][] content)
    {
        int length = content.Sum(c => c.Length);
        var record = new byte[8 + length];
        BinaryPrimitives.WriteUInt16LittleEndian(record, (ushort)(version | (instance << 4)));
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(2), (ushort)type);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), (uint)length);
        int at = 8;
        foreach (var part in content)
        {
            part.CopyTo(record, at);
            at += part.Length;
        }
        return record;
    }

    private static byte[] Dwords(params uint[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    private static byte[] Container(int type, params byte[][] content) => Rec(type, 0xF, 0, content);

    private static byte[] Text(uint type, string text) =>
        Rec(0x0F9F, 0, 0, Dwords(type)).Concat(Rec(0x0FA0, 0, 0, Encoding.Unicode.GetBytes(text))).ToArray();

    private static byte[] OutlineRef(uint index) => Rec(0x0F9E, 0, 0, Dwords(index));

    private static byte[] Placeholder(byte kind) =>
        Container(0xF011, Rec(0x0BC3, 0, 0, Dwords(0), new byte[] { kind, 0, 0, 0 }));

    private static byte[] Shape(byte[] textbox, byte[]? clientData = null) =>
        Container(0xF004, clientData ?? Array.Empty<byte>(), Rec(0xF00D, 0xF, 0, textbox));

    private static byte[] Drawing(params byte[][] shapes) =>
        Container(0x040C, Container(0xF002, Container(0xF003, shapes)));

    private static byte[] Slide(params byte[][] shapes) => Container(0x03EE, Drawing(shapes));

    private static byte[] Notes(uint slideId, params byte[][] shapes) =>
        Container(0x03F0, Rec(0x03F1, 1, 0, Dwords(slideId, 0)), Drawing(shapes));

    private static byte[] Persist(uint persistId, uint slideId) =>
        Rec(0x03F3, 0, 0, Dwords(persistId, 0, 0, slideId, 0));

    private static byte[] List(int instance, params byte[][] content) => Rec(0x0FF0, 0xF, instance, content);

    /// <summary>
    /// One save after another: each appends its objects, a directory of where they are and a <c>UserEditAtom</c>.
    /// </summary>
    private static byte[] Deck(uint documentId, params (uint Id, byte[] Record)[][] saves)
    {
        var stream = new List<byte>();
        uint lastEdit = 0;
        foreach (var save in saves)
        {
            var directory = new List<byte>();
            foreach (var (id, record) in save)
            {
                directory.AddRange(Dwords(id | (1u << 20), (uint)stream.Count));
                stream.AddRange(record);
            }
            uint directoryAt = (uint)stream.Count;
            stream.AddRange(Rec(0x1772, 0, 0, directory.ToArray()));
            uint editAt = (uint)stream.Count;
            stream.AddRange(Rec(0x0FF5, 0, 0, Dwords(0, 0, lastEdit, directoryAt, documentId, 0, 0)));
            lastEdit = editAt;
        }
        var currentUser = Rec(0x0FF6, 0, 0, Dwords(20, 0xE391C05F, lastEdit, 0, 0, 0));
        return CfbBuilder.Build(("PowerPoint Document", stream.ToArray()), ("Current User", currentUser));
    }

    private static InternalDocument Read(byte[] file) =>
        new PptExtractor().Extract(file, "application/vnd.ms-powerpoint", new ExtractionConfig());

    private static List<string> TextOf(InternalDocument doc, uint slide) =>
        doc.Elements.Where(e => e.Page == slide && e.Text.Length > 0).Select(e => e.Text).ToList();

    // ── tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public void ShapesGroupedTooDeepAreReported()
    {
        byte[] deep = Shape(Text(OtherText, "lost"));
        for (int i = 0; i < 70; i++) deep = Container(0xF003, deep);
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0, Persist(2, 256)))),
            (2, Slide(Shape(Text(OtherText, "kept")), deep)),
        });
        var doc = Assert.Single(new Extractor().Extract(ExtractInput.FromBytes(file, "application/vnd.ms-powerpoint"), new ExtractionConfig()).Results);
        Assert.Contains("kept", doc.Content);
        Assert.DoesNotContain("lost", doc.Content);
        Assert.Single(doc.ProcessingWarnings, w => w.Message.Contains("Shapes grouped more than 64 levels"));
    }

    [Fact]
    public void PlaceholderTextIsReadFromTheOutline()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0,
                Persist(2, 256), Text(TitleText, "Budget"), Text(BodyText, "Income\rCosts"),
                Persist(3, 257), Text(TitleText, "Outlook"), Text(BodyText, "Growth")))),
            (2, Slide(Shape(OutlineRef(0)), Shape(Text(OtherText, "A text box")), Shape(OutlineRef(1)))),
            (3, Slide(Shape(OutlineRef(0)), Shape(OutlineRef(1)))),
        });

        var doc = Read(file);

        Assert.Equal(new[] { "Budget", "A text box", "Income", "Costs" }, TextOf(doc, 1));
        Assert.Equal(new[] { "Outlook", "Growth" }, TextOf(doc, 2));
        Assert.Equal(new[] { "Budget", "Outlook" },
            doc.Elements.Where(e => e.Kind.Tag == ElementKindTag.Slide).Select(e => e.Text));
    }

    [Fact]
    public void OutlineTextNoShapeNamesIsKeptOnce()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0,
                Persist(2, 256), Text(TitleText, "Title"), Text(BodyText, "Orphan"), Text(BodyText, "Copied")))),
            (2, Slide(Shape(OutlineRef(0)), Shape(Text(OtherText, "Copied")))),
        });

        Assert.Equal(new[] { "Title", "Orphan", "Copied" }, TextOf(Read(file), 1));
    }

    [Fact]
    public void SlidesFollowThePresentationNotTheStream()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (2, Slide(Shape(Text(OtherText, "Second in the show")))),
            (3, Slide(Shape(Text(OtherText, "First in the show")))),
            (4, Slide(Shape(Text(OtherText, "Deleted")))),
            (1, Container(0x03E8, List(0, Persist(3, 257), Persist(2, 256)))),
        });

        var doc = Read(file);

        Assert.Equal(new[] { "First in the show" }, TextOf(doc, 1));
        Assert.Equal(new[] { "Second in the show" }, TextOf(doc, 2));
        Assert.DoesNotContain(doc.Elements, e => e.Text == "Deleted");
    }

    [Fact]
    public void ALaterSaveReplacesWhatItRewrote()
    {
        var file = Deck(1,
            new (uint, byte[])[]
            {
                (1, Container(0x03E8, List(0, Persist(2, 256), Persist(3, 257)))),
                (2, Slide(Shape(Text(OtherText, "Old wording")))),
                (3, Slide(Shape(Text(OtherText, "Never changed")))),
            },
            new (uint, byte[])[] { (2, Slide(Shape(Text(OtherText, "New wording")))) });

        var doc = Read(file);

        Assert.Equal(new[] { "New wording" }, TextOf(doc, 1));
        Assert.Equal(new[] { "Never changed" }, TextOf(doc, 2));
        Assert.DoesNotContain(doc.Elements, e => e.Text == "Old wording");
    }

    [Fact]
    public void MasterPromptsAreNotSlideText()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8,
                List(1, Persist(5, 0x80000001), Text(TitleText, "Click to edit Master title style")),
                List(0, Persist(2, 256)))),
            (5, Container(0x03F8, Drawing(Shape(Text(TitleText, "Click to edit Master title style"))))),
            (6, Slide(Shape(Text(TitleText, "Title master prompt")))),
            (2, Slide(Shape(Text(OtherText, "Only this")))),
        });

        var doc = Read(file);

        Assert.Equal(new[] { "Only this" }, doc.Elements.Where(e => e.Text.Length > 0).Select(e => e.Text));
    }

    [Fact]
    public void NotesGoWithTheSlideTheyName()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8,
                List(0, Persist(2, 256), Persist(3, 257)),
                List(2, Persist(9, 1)))),
            (2, Slide(Shape(Text(OtherText, "Slide one")))),
            (3, Slide(Shape(Text(OtherText, "Slide two")))),
            (8, Notes(NotesMaster, Shape(Text(NotesText, "Click to edit Master text styles")))),
            (9, Notes(257,
                Shape(Text(OtherText, "7"), Placeholder(0x08)),
                Shape(Text(NotesText, "Say this aloud")))),
        });

        var doc = Read(file);

        Assert.Equal(new[] { "Slide one" }, TextOf(doc, 1));
        Assert.Equal(new[] { "Slide two", "Say this aloud" }, TextOf(doc, 2));
        Assert.Single(doc.Elements, e => e.Kind.Tag == ElementKindTag.RawBlock && e.Text == "Say this aloud");
        Assert.DoesNotContain(doc.Elements, e => e.Text.StartsWith("Click to edit"));
    }

    [Fact]
    public void NotesReachEveryOutputFormat()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0, Persist(2, 256)), List(2, Persist(9, 1)))),
            (2, Slide(Shape(Text(OtherText, "Slide one")))),
            (9, Notes(256, Shape(Text(NotesText, "Say this aloud")))),
        });

        foreach (var (format, expected) in new[]
        {
            (OutputFormat.Plain, "Say this aloud"),
            (OutputFormat.Markdown, "<!-- Speaker notes:\nSay this aloud\n-->"),
            (OutputFormat.Html, "<aside class=\"notes\">\n<p>Say this aloud</p>\n</aside>"),
            (OutputFormat.Djot, "::: notes\nSay this aloud\n:::"),
        })
        {
            var result = new Extractor().Extract(
                ExtractInput.FromBytes(file, "application/vnd.ms-powerpoint"),
                new ExtractionConfig { OutputFormat = format }).Results[0];
            Assert.Contains(expected, result.Content);
            var page = Assert.Single(result.Pages!);
            Assert.Equal("Say this aloud", page.SpeakerNotes);
            Assert.DoesNotContain("Say this aloud", page.Content);
        }
    }

    [Fact]
    public void WordArtIsSlideText()
    {
        static byte[] Properties(string text, uint flags)
        {
            var data = Encoding.Unicode.GetBytes(text + "\0");
            var entries = new byte[12];
            BinaryPrimitives.WriteUInt16LittleEndian(entries, 0x80C0);
            BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(2), (uint)data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan(6), 0x00FF);
            BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(8), flags);
            return Rec(0xF00B, 3, 2, entries, data);
        }
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0, Persist(2, 256)))),
            (2, Slide(
                Container(0xF004, Properties("Grand Opening", 0x40004000)),
                Container(0xF004, Properties("Your Text Here", 0x40000000)))),
        });

        Assert.Equal(new[] { "Grand Opening" }, TextOf(Read(file), 1));
    }

    [Fact]
    public void ADamagedSlideCostsOnlyItself()
    {
        var damaged = Slide(Shape(Text(OtherText, "Broken")));
        // The drawing claims to be far longer than the slide that holds it.
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(12), 0x7FFFFFF0);
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0, Persist(2, 256), Persist(3, 257)))),
            (2, damaged),
            (3, Slide(Shape(Text(OtherText, "Intact")))),
        });

        Assert.Equal(new[] { "Intact" }, TextOf(Read(file), 2));
    }

    [Fact]
    public void AFileWithoutAPersistChainIsReadInStreamOrder()
    {
        var stream = Container(0x03E8, List(0, Persist(2, 256), Text(TitleText, "First")))
            .Concat(Slide(Shape(OutlineRef(0)), Shape(Text(OtherText, "One"))))
            .Concat(Slide(Shape(Text(OtherText, "Two"))))
            .ToArray();

        var doc = Read(CfbBuilder.Build(("PowerPoint Document", stream)));

        Assert.Equal(new[] { "First", "One" }, TextOf(doc, 1));
        Assert.Equal(new[] { "Two" }, TextOf(doc, 2));
    }

    [Fact]
    public void MutatedPresentationsNeverEscapeWithAnUnexpectedException()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0, Persist(2, 256), Text(TitleText, "Title")), List(2, Persist(9, 1)))),
            (2, Slide(Shape(OutlineRef(0)), Shape(Text(OtherText, "Box")))),
            (9, Notes(256, Shape(Text(NotesText, "Notes")))),
        });
        var random = new Random(20261222);
        for (int round = 0; round < 3000; round++)
        {
            var copy = (byte[])file.Clone();
            for (int i = 0; i < 1 + round % 4; i++)
                copy[random.Next(512, copy.Length)] = (byte)random.Next(256);
            try { Read(copy); }
            catch (InvalidDataException) { }
        }
    }

    [Fact]
    public void ACompoundFileMayHoldGarbageAboveAStreamsSize()
    {
        var file = Deck(1, new (uint, byte[])[]
        {
            (1, Container(0x03E8, List(0, Persist(2, 256)))),
            (2, Slide(Shape(Text(OtherText, "Readable")))),
        });
        // [MS-CFB] 2.6.1: in a version 3 file the high half of a directory entry's size is not to be relied on.
        int directory = 512 * (1 + (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(48)));
        for (int entry = 0; entry < 3; entry++)
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(directory + entry * 128 + 124), 0x00300031);

        Assert.Equal(new[] { "Readable" }, TextOf(Read(file), 1));
    }
}
