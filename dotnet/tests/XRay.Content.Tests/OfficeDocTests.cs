using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Word 97-2003 documents: notes, headers, tables, list numbers, character properties and pictures.</summary>
public sealed class OfficeDocTests
{
    private const string Mime = "application/msword";
    private static readonly byte[] Cell = DocBuilder.Sprm(0x2416, 1);
    private static readonly byte[] Row = [.. Cell, .. DocBuilder.Sprm(0x2417, 1)];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private static string Extract(DocBuilder doc, OutputFormat? format = null) =>
        OfficeTestFiles.Extract(doc.Build(), Mime, format ?? OutputFormat.Plain).Content.Trim();

    private static InternalDocument Read(DocBuilder doc, ExtractionConfig? config = null) =>
        new DocExtractor().Extract(doc.Build(), Mime, config ?? new ExtractionConfig());

    private static byte[] Script(byte value) => DocBuilder.Sprm(0x2A48, value);
    private static byte[] Nested(byte depth, params byte[][] more) =>
        [.. Cell, .. DocBuilder.Sprm(0x6649, depth, 0, 0, 0), .. more.SelectMany(m => m)];

    [Fact]
    public void EachFootnoteIsOneDefinition()
    {
        var doc = new DocBuilder { Body = "Body\r", Footnotes = "First\rline\rSecond\r\r" };
        doc.Tables[3] = DocBuilder.Longs32(0, 11, 18, 19);

        var notes = Read(doc).Elements.Where(e => e.Kind.Tag == ElementKindTag.FootnoteDefinition).ToList();

        Assert.Equal(["First line", "Second"], notes.Select(n => n.Text));
        Assert.Equal(["fn1", "fn2"], notes.Select(n => n.Anchor));
        Assert.All(notes, n => Assert.Equal(ContentLayer.Footnote, n.Layer));
    }

    [Fact]
    public void FootnotesWithoutATableAreOneFootnoteWithAWarning()
    {
        var read = Read(new DocBuilder { Body = "Body\r", Footnotes = "First\rSecond\r" });

        Assert.Equal("First Second", Assert.Single(read.Elements, e => e.Kind.Tag == ElementKindTag.FootnoteDefinition).Text);
        Assert.Contains(read.ProcessingWarnings, w => w.Message.StartsWith("Footnote table (PlcffndTxt) is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void HeadersAndFootersAreOnTheirLayers()
    {
        var doc = new DocBuilder { Body = "Body\r", Headers = "Head\rFoot\r\r" };
        // Six separators, then even header, odd header, even footer, odd footer, first header, first footer.
        doc.Tables[11] = DocBuilder.Longs32(0, 0, 0, 0, 0, 0, 0, 0, 5, 5, 10, 10, 10, 11);

        var elements = Read(doc).Elements;

        Assert.Equal(ContentLayer.Header, Assert.Single(elements, e => e.Text == "Head").Layer);
        Assert.Equal(ContentLayer.Footer, Assert.Single(elements, e => e.Text == "Foot").Layer);
    }

    [Fact]
    public void CommentsEndnotesAndTextBoxesAreKept()
    {
        var doc = new DocBuilder
        {
            Body = "Body\r", Comments = "Remark\r\r", Endnotes = "Ending\r\r", TextBoxes = "Boxed\r", HeaderTextBoxes = "Letterhead\r",
        };
        doc.Tables[5] = DocBuilder.Longs32(0, 7, 8);
        doc.Tables[47] = DocBuilder.Longs32(0, 7, 8);

        var read = Read(doc);

        Assert.Equal("Remark", Assert.Single(read.Elements, e => e.Kind.Tag == ElementKindTag.CommentDefinition).Text);
        Assert.Equal("Ending", Assert.Single(read.Elements, e => e.Kind.Tag == ElementKindTag.FootnoteDefinition).Text);
        Assert.Equal(ContentLayer.Body, Assert.Single(read.Elements, e => e.Text == "Boxed").Layer);
        Assert.Equal(ContentLayer.Header, Assert.Single(read.Elements, e => e.Text == "Letterhead").Layer);
        Assert.Empty(read.ProcessingWarnings);
    }

    [Fact]
    public void ATableIsATable()
    {
        var doc = new DocBuilder { Body = "Before\rA\aB1\rB2\a\aC\aD\a\aAfter\r" }
            .WithParagraphs([], Cell, Cell, Cell, Row, Cell, Cell, Row, []);

        var read = Read(doc);

        Assert.Equal([["A", "B1\nB2"], ["C", "D"]], Assert.Single(read.Tables).Cells);
        Assert.Equal(["Before", "", "After"], read.Elements.Select(e => e.Text));
    }

    [Fact]
    public void ANestedTableFollowsTheOneItIsIn()
    {
        var innerCell = Nested(2, DocBuilder.Sprm(0x244B, 1));
        var innerRow = Nested(2, DocBuilder.Sprm(0x244B, 1), DocBuilder.Sprm(0x244C, 1));
        var doc = new DocBuilder { Body = "Lead\rx\ry\r\rTail\aB\a\a" }
            .WithParagraphs(Cell, innerCell, innerCell, innerRow, Cell, Cell, Row);

        var tables = Read(doc).Tables;

        Assert.Equal(2, tables.Count);
        Assert.Equal([["Lead\nTail", "B"]], tables[0].Cells);
        Assert.Equal([["x", "y"]], tables[1].Cells);
    }

    [Fact]
    public void ATableCountsAgainstTheCellLimit()
    {
        var doc = new DocBuilder { Body = "A\aB\a\aC\aD\a\a" }.WithParagraphs(Cell, Cell, Row, Cell, Cell, Row);

        var result = OfficeTestFiles.Run(doc.Build(), Mime, OutputFormat.Plain, new SecurityLimits { MaxTableCells = 3 });

        // What fits is kept, and a warning says the rest is missing.
        Assert.Equal(["A B", "C"], Assert.Single(result.Results).Tables.SelectMany(t => t.Cells).Select(row => string.Join(' ', row)));
        Assert.Contains(result.Results[0].ProcessingWarnings, w => w.Message.Contains("max_table_cells", StringComparison.Ordinal));
    }

    [Fact]
    public void TextPastTheLimitIsCutWithAWarning()
    {
        var doc = new DocBuilder { Body = "Hello there\rand more\r" };

        var result = Assert.Single(OfficeTestFiles.Run(doc.Build(), Mime, OutputFormat.Plain, new SecurityLimits { MaxContentSize = 5_000 }).Results);
        var longer = new DocBuilder { Body = string.Concat(Enumerable.Repeat("Hello there\r", 1000)) };
        var cut = Assert.Single(OfficeTestFiles.Run(longer.Build(), Mime, OutputFormat.Plain, new SecurityLimits { MaxContentSize = 5_000 }).Results);

        Assert.Empty(result.ProcessingWarnings);
        Assert.StartsWith("Hello there", cut.Content);
        Assert.Contains(cut.ProcessingWarnings, w => w.Message.Contains("max_content_size", StringComparison.Ordinal));
    }

    [Fact]
    public void ListNumbersAreInTheText()
    {
        byte[] first = DocBuilder.InList(0), second = DocBuilder.InList(1);
        var doc = new DocBuilder { Body = "One\ra\rb\rBreak\rTwo\rc\r" }
            .WithParagraphs(first, second, second, [], first, second)
            .WithList(DocBuilder.ListLevel(1, 0, "\0."), DocBuilder.ListLevel(1, 4, "\0.\u0001)"));

        string text = Extract(doc);

        foreach (string line in new[] { "1. One", "1.a) a", "1.b) b", "2. Two", "2.a) c" }) Assert.Contains(line, text);
    }

    [Fact]
    public void AnEmptyListParagraphStillCounts()
    {
        byte[] item = DocBuilder.InList(0);
        var doc = new DocBuilder { Body = "One\r\rThree\r" }.WithParagraphs(item, item, item)
            .WithList(DocBuilder.ListLevel(1, 2, "(\0)"));

        string text = Extract(doc);

        Assert.Contains("(i) One", text);
        Assert.Contains("(iii) Three", text);
    }

    [Fact]
    public void AStartOverrideAppliesOnce()
    {
        byte[] item = DocBuilder.InList(0);
        var doc = new DocBuilder { Body = "A\rB\r" }.WithParagraphs(item, item).WithList(DocBuilder.ListLevel(1, 0, "\0."));
        doc.Tables[74] = [.. DocBuilder.Longs32(1, 77, 0, 0, 1), .. DocBuilder.Longs32(0, 5, 0x10)];

        string text = Extract(doc);

        Assert.Contains("5. A", text);
        Assert.Contains("6. B", text);
    }

    [Theory]
    [InlineData(0x00, "1.")]
    [InlineData(0x08, "2.")]
    public void ALevelThatDoesNotRestartGoesOn(byte flags, string expected)
    {
        var doc = new DocBuilder { Body = "A\rx\rB\ry\r" }
            .WithParagraphs(DocBuilder.InList(0), DocBuilder.InList(1), DocBuilder.InList(0), DocBuilder.InList(1))
            .WithList(DocBuilder.ListLevel(1, 0, "\0."), DocBuilder.ListLevel(1, 0, "\u0001.", flags));

        Assert.Contains($"{expected} y", Extract(doc));
    }

    [Fact]
    public void ALevelWithoutAMarkerIsAParagraph()
    {
        var doc = new DocBuilder { Body = "A\r" }.WithParagraphs(DocBuilder.InList(0)).WithList(DocBuilder.ListLevel(1, 255, ""));

        Assert.Equal(ElementKindTag.Paragraph, Assert.Single(Read(doc).Elements).Kind.Tag);
    }

    [Fact]
    public void ScriptsAreMarked()
    {
        var doc = new DocBuilder { Body = "x2 H2O\r", Characters = { (1, 2, Script(1)), (4, 5, Script(2)) } };

        Assert.Equal("<p>x<sup>2</sup> H<sub>2</sub>O</p>", Extract(doc, OutputFormat.Html));
    }

    [Fact]
    public void APieceSetsTheScriptOfItsText()
    {
        var compact = new DocBuilder { Body = "up\r", PieceProperties = 0x68 << 1 | 1 << 8 };
        var grouped = new DocBuilder { Body = "down\r", PieceProperties = 1, Complex = [1, 3, 0, .. Script(2)] };
        var missing = new DocBuilder { Body = "plain\r", PieceProperties = 5, Characters = { (0, 5, Script(1)) } };

        Assert.Equal("<p><sup>up</sup></p>", Extract(compact, OutputFormat.Html));
        Assert.Equal("<p><sub>down</sub></p>", Extract(grouped, OutputFormat.Html));
        Assert.Equal("<p><sup>plain</sup></p>", Extract(missing, OutputFormat.Html));
        Assert.Contains(Read(missing).ProcessingWarnings, w => w.Message.StartsWith("Missing or malformed DOC piece", StringComparison.Ordinal));
    }

    [Fact]
    public void ACharacterStyleSetsTheScript()
    {
        // Style 0 is empty; style 1 is a character style with a superscript.
        byte[] style = [0, 0, 0xF2, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, .. Script(1), 0];
        byte[] sheet = [6, 0, 2, 0, 10, 0, 0, 0, 0, 0, (byte)style.Length, 0, .. style];
        var doc = new DocBuilder { Body = "x2\r", Characters = { (1, 2, DocBuilder.Sprm(0x4A30, 1, 0)) } };
        doc.Tables[1] = sheet;

        Assert.Equal("<p>x<sup>2</sup></p>", Extract(doc, OutputFormat.Html));
        Assert.Empty(Read(doc).ProcessingWarnings);
    }

    [Fact]
    public void MalformedCharacterPropertiesLeaveTheText()
    {
        var doc = new DocBuilder { Body = "text\r", Characters = { (0, 4, [0x48, 0x2A]) } };

        Assert.Equal("text", Extract(doc));
        Assert.Contains(Read(doc).ProcessingWarnings, w => w.Message.StartsWith("Malformed DOC character", StringComparison.Ordinal));
    }

    [Fact]
    public void DeletedTextIsLeftOut()
    {
        var deleted = DocBuilder.Sprm(0x0800, 1);
        var paragraph = new DocBuilder { Body = "keep drop keep\r", Characters = { (5, 10, deleted) } };
        // The first row is deleted; of the second only a cell is.
        var table = new DocBuilder { Body = "A\aB\a\aC\aD\a\a", Characters = { (0, 5, deleted), (5, 6, deleted) } }
            .WithParagraphs(Cell, Cell, Row, Cell, Cell, Row);

        Assert.Equal("keep keep", Extract(paragraph));
        Assert.Equal([["", "D"]], Assert.Single(Read(table).Tables).Cells);
    }

    [Fact]
    public void AFieldInstructionAcrossParagraphsIsLeftOut()
    {
        var doc = new DocBuilder { Body = "\u0013TOC \\o\rmore\u0014Contents\rlast\u0015 end\r" };

        Assert.Equal("Contents\n\nlast end", Extract(doc));
    }

    [Fact]
    public void WideTextIsReadAsWritten()
    {
        // Chinese characters whose two bytes are both printable, a pair beyond the BMP and half of one.
        Assert.Equal("\u6162\u6364 \U0001F600 end", Extract(new DocBuilder { Body = "\u6162\u6364 \U0001F600 \uD83Dend\r" }));
    }

    [Fact]
    public void APieceThatRunsPastTheStreamIsReported()
    {
        var doc = new DocBuilder { Body = "text\r", UndeclaredLength = 5000 };

        Assert.StartsWith("text", Extract(doc), StringComparison.Ordinal);
        Assert.Contains(Read(doc).ProcessingWarnings, w => w.Message.Contains("past the end of the WordDocument stream", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0x1234, 0xC1, 0x0200)]
    [InlineData(0xA5DC, 0x65, 0x0004)]
    [InlineData(0xA5EC, 0x68, 0x0004)]
    public void UnsupportedHeadersAreErrors(int magic, int version, int flags)
    {
        var doc = new DocBuilder { Body = "text\r", Magic = (ushort)magic, Version = (ushort)version, Flags = (ushort)flags };

        Assert.NotEmpty(OfficeTestFiles.Run(doc.Build(), Mime, OutputFormat.Plain).Errors);
    }

    private static DocBuilder InlinePicture()
    {
        byte[] art = DocBuilder.Record(0, 0x6E0, 0xF01E, new byte[17], Png);
        var header = new byte[68];
        BitConverter.TryWriteBytes(header, 68 + art.Length);
        header[4] = 68;
        header[6] = 100;
        return new DocBuilder
        {
            Body = "Before\u0001after\r",
            Data = [.. header, .. art],
            Characters = { (6, 7, [.. DocBuilder.Sprm(0x0855, 1), .. DocBuilder.Sprm(0x6A03, 0, 0, 0, 0)]) },
        };
    }

    [Fact]
    public void AnInlinePictureIsWhereItsCharacterIs()
    {
        var read = Read(InlinePicture(), new ExtractionConfig { ExtractImages = true });

        Assert.Equal([ElementKindTag.Paragraph, ElementKindTag.Image, ElementKindTag.Paragraph], read.Elements.Select(e => e.Kind.Tag));
        Assert.Equal(["Before", "", "after"], read.Elements.Select(e => e.Text));
        Assert.Equal(Png, Assert.Single(read.Images).Data);
        Assert.Equal("Beforeafter", Extract(InlinePicture()));
    }

    [Fact]
    public void AFloatingPictureIsWhereItIsAnchored()
    {
        var doc = new DocBuilder { Body = "One\r\b\rTwo\r", AfterText = DocBuilder.Record(0, 0x6E0, 0xF01E, new byte[17], Png) };
        var block = new byte[36];
        BitConverter.TryWriteBytes(block.AsSpan(28), doc.AfterTextOffset);
        byte[] shape = DocBuilder.Record(15, 0, 0xF004,
            DocBuilder.Record(2, 75, 0xF00A, DocBuilder.Longs32(1025, 0)),
            DocBuilder.Record(3, 1, 0xF00B, [0x04, 0x41], DocBuilder.Longs32(1)));
        doc.Tables[50] =
        [
            .. DocBuilder.Record(15, 0, 0xF000, DocBuilder.Record(15, 1, 0xF001, DocBuilder.Record(2, 6, 0xF007, block))),
            0, .. DocBuilder.Record(15, 0, 0xF002, DocBuilder.Record(15, 0, 0xF003, shape)),
        ];
        var anchor = new byte[26];
        BitConverter.TryWriteBytes(anchor, 1025);
        doc.Tables[40] = [.. DocBuilder.Longs32(4, 9), .. anchor];

        var read = Read(doc, new ExtractionConfig { ExtractImages = true });

        Assert.Equal(["One", "", "Two"], read.Elements.Select(e => e.Text));
        Assert.Equal(Png, Assert.Single(read.Images).Data);
        Assert.Empty(read.ProcessingWarnings);
    }

    [Fact]
    public void TruncatedDocumentsDoNotEscapeTheirErrors()
    {
        byte[] file = InlinePicture().WithList(DocBuilder.ListLevel(1, 0, "\0.")).Build();
        for (int length = 0; length < file.Length; length += 97)
        {
            OfficeTestFiles.Run(file[..length], Mime, OutputFormat.Markdown);
            byte[] changed = (byte[])file.Clone();
            for (int i = length; i < Math.Min(length + 4, changed.Length); i++) changed[i] ^= 0xFF;
            OfficeTestFiles.Run(changed, Mime, OutputFormat.Markdown);
        }
    }
}
