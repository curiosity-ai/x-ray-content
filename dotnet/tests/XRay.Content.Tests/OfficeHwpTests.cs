using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.OfficeTestFiles;

namespace XRay.Content.Tests;

/// <summary>Rules of <c>extractors/hwp.rs</c>, <c>extraction/hwp</c> and <c>extractors/hwpx.rs</c>.</summary>
public class OfficeHwpTests
{
    private const string HwpMime = "application/x-hwp";
    private const string HwpxMime = "application/haansofthwpx";
    private const int ParaHeader = 66, ParaText = 67, ListHeader = 72, TableTag = 77, EqEdit = 88, BinData = 18;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. "rest of a picture"u8];

    // ── HWP ───────────────────────────────────────────────────────────────────

    private static byte[] Record(int tag, int level, byte[] data) =>
        [.. BitConverter.GetBytes((uint)(tag | (level << 10) | (data.Length << 20))), .. data];

    private static byte[] Units(params ushort[] units) => units.SelectMany(BitConverter.GetBytes).ToArray();

    private static byte[] Line(string text, int level = 0) =>
        [.. Record(ParaHeader, level, new byte[24]), .. Record(ParaText, level + 1, Encoding.Unicode.GetBytes(text))];

    private static byte[] TableRecord(int level, ushort rows, ushort columns) => Record(TableTag, level, Units(0, 0, rows, columns));

    private static byte[] CellRecord(int level, ushort row, ushort column) => Record(ListHeader, level, Units(1, 0, 0, 0, column, row, 1, 1));

    private static byte[] Equation(string script) =>
        Record(EqEdit, 2, [.. Units(0, 0, (ushort)script.Length), .. Encoding.Unicode.GetBytes(script)]);

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(data);
        return output.ToArray();
    }

    private static byte[] Hwp(bool compressed, byte[] section, params (string, byte[])[] streams)
    {
        byte[] header = new byte[256];
        "HWP Document File"u8.CopyTo(header);
        header[36] = (byte)(compressed ? 1 : 0);
        return CfbBuilder.Build([("FileHeader", header), ("BodyText/Section0", compressed ? Deflate(section) : section), .. streams]);
    }

    private static ExtractedDocument Read(byte[] file, OutputFormat? format = null, SecurityLimits? limits = null) =>
        Extract(file, HwpMime, format ?? OutputFormat.Plain, limits);

    [Fact]
    public void AHyphenOrAFixedSpaceTakesOneUnit()
    {
        Assert.Equal("semi-detached house now\tend", Read(Hwp(true, Line(
            "semi\x18" + "detached\x1Ehouse\x1Fnow\t\0\0\0\0\0\0\tend"))).Content.Trim());
    }

    [Fact]
    public void ATableIsReadByTheAddressOfItsCells()
    {
        byte[] section =
        [
            .. Line("Before"),
            .. TableRecord(2, 2, 2),
            .. CellRecord(2, 0, 0), .. Line("spans", 2),
            .. CellRecord(2, 1, 1), .. Line("low", 2), .. Line("lines", 2),
            .. Line("After"),
        ];
        var doc = Read(Hwp(true, section), OutputFormat.Json);
        Assert.Equal([["spans", ""], ["", "low\nlines"]], Assert.Single(doc.Tables!).Cells);
        string plain = Read(Hwp(true, section)).Content;
        Assert.True(plain.IndexOf("Before") < plain.IndexOf("spans") && plain.IndexOf("spans") < plain.IndexOf("After"));
        Assert.Equal(1, plain.Split("low").Length - 1);
    }

    [Fact]
    public void ANestedTableIsATableOfItsOwn()
    {
        byte[] Nested(byte[] inner) =>
        [
            .. Line("Before"),
            .. TableRecord(2, 1, 1), .. CellRecord(2, 0, 0), .. Line("outer", 2), .. inner,
            .. Line("After"),
        ];
        var doc = Read(Hwp(true, Nested([.. TableRecord(4, 1, 1), .. CellRecord(4, 0, 0), .. Line("inner", 4)])));
        Assert.Equal(["outer", "inner"], doc.Tables!.Select(t => t.Cells[0][0]));

        // One whose cells do not fit its grid stays text of the cell that holds it.
        doc = Read(Hwp(true, Nested([.. TableRecord(4, 1, 1), .. CellRecord(4, 5, 5), .. Line("inner", 4)])));
        Assert.Equal("outer\ninner", Assert.Single(doc.Tables!).Cells[0][0]);
    }

    [Fact]
    public void ATableRecordLargerThanTheLimitIsSkipped()
    {
        var doc = Read(Hwp(true, [.. Line("Before"), .. TableRecord(2, 60_000, 60_000), .. Line("After")]));
        Assert.Contains("After", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "hwp" && w.Message.Contains("size limit"));

        // Tables of a few bytes share what the document may be padded with.
        var many = Enumerable.Range(0, 50).SelectMany(_ => (byte[])[.. Line("Next"), .. TableRecord(2, 100, 1000)]).ToArray();
        Assert.Equal(10, Read(Hwp(true, [.. Line("Before"), .. many])).Tables!.Count);
    }

    [Fact]
    public void AnEquationTakesThePlaceOfItsControl()
    {
        string control = "\x0B" + "\u6564\u6571\0\0\0\0\x0B";
        Assert.Contains(@"Area $\frac{a}{b}$ of", Read(Hwp(true, [.. Line($"Area {control} of"), .. Equation("a over b")])).Content);
        var doc = Read(Hwp(true, [.. Line(control), .. Equation("x LEQ sqrt{y}")]), OutputFormat.Markdown);
        Assert.Contains(@"x\leq\sqrt{y}", doc.Content);
    }

    [Theory]
    [InlineData("x LEQ y", @"x\leq y")]
    [InlineData("{a + b} over {c +- d}", @"\frac{a+b}{c\pm d}")]
    [InlineData("root 3 of {x}", @"\sqrt[3]{x}")]
    [InlineData("pmatrix{a & b # c & d}", @"\begin{pmatrix} a & b \\ c & d \end{pmatrix}")]
    [InlineData("alpha x ^{2n}", @"\alpha x^{2n}")]
    [InlineData("a } b", "ab")]
    [InlineData("speed", "speed")]
    public void AnEquationScriptIsLatex(string script, string latex) =>
        Assert.Equal(latex, XRay.Content.Internal.Hwp.HwpEquation.ToLatex(script).Replace("a b", "ab"));

    [Fact]
    public void ADeeplyNestedEquationScriptEnds()
    {
        XRay.Content.Internal.Hwp.HwpEquation.ToLatex(new string('{', 60_000));
        XRay.Content.Internal.Hwp.HwpEquation.ToLatex(string.Concat(Enumerable.Repeat("sqrt ", 12_000)));
    }

    [Fact]
    public void PicturesAreInflatedAsTheirRecordSays()
    {
        byte[] Item(int properties, ushort id) => Record(BinData, 0, Units((ushort)properties, id));
        var doc = Read(Hwp(true, Line("Text"),
            ("DocInfo", Deflate([.. Item(0x01, 1), .. Item(0x21, 10)])),
            ("BinData/BIN0001.png", Deflate(Png)),
            ("BinData/BIN000A.png", Png),
            ("BinData/BIN0003.png", "not deflate data"u8.ToArray())));
        Assert.Equal(["BinData/BIN0001.png", "BinData/BIN000A.png"], doc.Images!.Select(i => i.SourcePath));
        Assert.All(doc.Images!, i => { Assert.Equal(Png, i.Data); Assert.Equal("png", i.Format); });
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("BIN0003"));
    }

    [Fact]
    public void WhatStreamsInflateToIsLimited()
    {
        var large = Line(new string('a', 2000));
        var limits = new SecurityLimits { MaxContentSize = 1000 };
        Assert.Single(Run(Hwp(true, large), HwpMime, OutputFormat.Plain, limits).Errors);

        // A picture over the limit is left out, and the document stays.
        var doc = Read(Hwp(true, Line("Text"), ("BinData/BIN0001.bmp", Deflate(new byte[50_000]))), limits: limits);
        Assert.Contains("Text", doc.Content);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("BIN0001.bmp") && w.Message.Contains("size limit"));
    }

    [Fact]
    public void ACutSectionSaysSo()
    {
        var doc = Read(Hwp(true, [.. Line("Kept"), .. BitConverter.GetBytes((uint)ParaText | (500u << 20)), 1, 2]));
        Assert.Equal("Kept", doc.Content.Trim());
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("stopped after 2 record(s)"));
    }

    // ── HWPX ──────────────────────────────────────────────────────────────────

    private static byte[] Hwpx(string section, string header = "", params (string, string)[] parts) => Zip(
    [
        ("Contents/section0.xml", $"<hs:sec xmlns:hs=\"s\" xmlns:hp=\"p\" xmlns:hc=\"c\">{section}</hs:sec>"),
        ("Contents/header.xml", $"<hh:head xmlns:hh=\"h\">{header}</hh:head>"),
        .. parts,
    ]);

    private static ExtractedDocument ReadX(byte[] file, OutputFormat? format = null) => Extract(file, HwpxMime, format ?? OutputFormat.Plain);

    private static string P(string text, string rest = "", string attributes = "") =>
        $"<hp:p {attributes}><hp:run><hp:t>{text}</hp:t>{rest}</hp:run></hp:p>";

    private static string Tc(string content, int columns = 1, int rows = 1) =>
        $"<hp:tc><hp:subList>{content}</hp:subList><hp:cellSpan colSpan=\"{columns}\" rowSpan=\"{rows}\"/></hp:tc>";

    [Fact]
    public void AMergedCellKeepsTheColumnsUnderIt()
    {
        var doc = ReadX(Hwpx(P("", $"<hp:tbl><hp:tr>{Tc(P("tall"), 1, 2)}{Tc(P("b"))}</hp:tr><hp:tr>{Tc(P("c") + P("d"))}</hp:tr></hp:tbl>")));
        Assert.Equal([["tall", "b"], ["", "c\nd"]], Assert.Single(doc.Tables!).Cells);
    }

    [Fact]
    public void ANestedPackageTableIsReadOnce()
    {
        string inner = $"<hp:tbl><hp:tr>{Tc(P("inner"))}</hp:tr></hp:tbl>";
        var doc = ReadX(Hwpx(P("", $"<hp:tbl><hp:tr>{Tc(P("outer", inner))}</hp:tr></hp:tbl>")));
        Assert.Equal(["outer", "inner"], doc.Tables!.Select(t => t.Cells[0][0]));
    }

    [Fact]
    public void AVeryWideTableKeepsItsCellsInRowOrder()
    {
        string row = $"<hp:tr>{Tc(P("a"), 1000)}{Tc(P("b"), 1000)}</hp:tr>";
        var doc = ReadX(Hwpx(P("", $"<hp:tbl>{string.Concat(Enumerable.Repeat(row, 100))}</hp:tbl>")));
        Assert.Equal(["a", "b"], Assert.Single(doc.Tables!).Cells[0]);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "hwpx" && w.Message.Contains("grid limit"));
    }

    [Fact]
    public void PicturesAreFoundByTheirStem()
    {
        string Pic(string id) => $"<hp:pic><hc:img binaryItemIDRef=\"{id}\"/></hp:pic>";
        var doc = ReadX(Hwpx(P("See", Pic("image1") + Pic("gone")), "", ("BinData/image1.jpg", "picture")));
        var image = Assert.Single(doc.Images!);
        Assert.Equal("jpeg", image.Format);
        Assert.Equal("picture"u8.ToArray(), image.Data);
        Assert.Contains(doc.ProcessingWarnings, w => w.Message.Contains("'gone'"));
    }

    [Fact]
    public void NotesHeadersAndTextBoxesAreRead()
    {
        string note = $"<hp:ctrl><hp:footNote><hp:subList>{P("The note")}</hp:subList></hp:footNote></hp:ctrl>";
        string header = $"<hp:ctrl><hp:header><hp:subList>{P("Running head")}</hp:subList></hp:header></hp:ctrl>";
        string box = $"<hp:rect><hp:drawText><hp:subList>{P("In a box")}</hp:subList></hp:drawText></hp:rect>";
        var doc = ReadX(Hwpx(P("Body", note + header + box + "<hp:t> goes on</hp:t>") + P("Second", header)), OutputFormat.Markdown);
        Assert.Contains("Body[^1] goes on", doc.Content.Replace("\\", ""));
        Assert.Contains("[^1]:\n    The note", doc.Content);
        Assert.Contains("In a box", doc.Content);
        Assert.Equal(1, doc.Content.Split("The note").Length - 1);
        Assert.True(doc.Content.Split("Running head").Length - 1 <= 1);
    }

    [Fact]
    public void AnEquationFollowsItsParagraph()
    {
        string equation = "<hp:equation><hp:script>a over b</hp:script></hp:equation>";
        string content = ReadX(Hwpx(P("The ratio ", equation + "<hp:t> holds</hp:t>") + P("Next"))).Content;
        Assert.Contains("The ratio holds", content);
        Assert.True(content.IndexOf(@"\frac{a}{b}") is > 0 and var at && at < content.IndexOf("Next"));
    }

    [Fact]
    public void NumberedParagraphsShowTheirNumbers()
    {
        const string header = "<hh:numbering id=\"1\"><hh:paraHead level=\"1\" start=\"1\" numFormat=\"DIGIT\">^1.</hh:paraHead>"
            + "<hh:paraHead level=\"2\" start=\"1\" numFormat=\"HANGUL_SYLLABLE\">^1-^2)</hh:paraHead></hh:numbering>"
            + "<hh:bullet id=\"3\" char=\"●\"/>"
            + "<hh:paraPr id=\"5\"><hh:heading type=\"NUMBER\" idRef=\"1\" level=\"0\"/></hh:paraPr>"
            + "<hh:paraPr id=\"6\"><hh:heading type=\"NUMBER\" idRef=\"1\" level=\"1\"/></hh:paraPr>"
            + "<hh:paraPr id=\"7\"><hh:heading type=\"BULLET\" idRef=\"3\" level=\"0\"/></hh:paraPr>";
        string First(string text) => P(text, "", "paraPrIDRef=\"5\"");
        string Second(string text) => P(text, "", "paraPrIDRef=\"6\"");
        string content = ReadX(Hwpx(
            First("One") + Second("Under") + Second("Again") + First("Two") + Second("Anew") + P("Dot", "", "paraPrIDRef=\"7\""), header)).Content;
        Assert.Equal(["1. One", "1-가) Under", "1-나) Again", "2. Two", "2-가) Anew", "● Dot"],
            content.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void SpacesAndBreaksInTextAreKept() =>
        Assert.Equal("a b c\nd", ReadX(Hwpx(P("a<hp:nbSpace/>b<hp:tab/>c<hp:lineBreak/>d"))).Content.Trim());

    [Fact]
    public void SectionsAreReadInTheOrderOfTheirNumbers()
    {
        string Part(string text) => $"<hs:sec xmlns:hs=\"s\" xmlns:hp=\"p\">{P(text)}</hs:sec>";
        string content = ReadX(Hwpx(P("zero"), "", ("Contents/section10.xml", Part("ten")), ("Contents/section2.xml", Part("two")))).Content;
        Assert.True(content.IndexOf("two") < content.IndexOf("ten"));
    }
}
