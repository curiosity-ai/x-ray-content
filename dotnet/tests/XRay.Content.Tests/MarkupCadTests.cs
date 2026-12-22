using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Cad;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>DXF, IGES, IFC and STEP.</summary>
public class MarkupCadTests
{
    private static ExtractedDocument Extract(byte[] bytes, string? mime = null)
    {
        var input = ExtractInput.FromBytes(bytes, mime ?? Mime.DetectMimeTypeFromBytes(bytes)!);
        var result = new Extractor().Extract(input, new ExtractionConfig { OutputFormat = OutputFormat.Markdown });
        Assert.Empty(result.Errors);
        return result.Results[0];
    }

    private static List<List<string>> Table(ExtractedDocument doc, string firstCell) =>
        doc.Tables.First(t => t.Cells[0][0] == firstCell).Cells;

    private static readonly (int, string)[] Drawing =
    [
        (0, "SECTION"), (2, "HEADER"), (9, "$ACADVER"), (1, "AC1015"), (9, "$DWGCODEPAGE"), (3, "ANSI_1252"), (9, "$INSUNITS"), (70, "4"),
        (9, "$EXTMIN"), (10, "0"), (20, "-1.5"), (9, "$EXTMAX"), (10, "10"), (20, "20"), (0, "ENDSEC"),
        (0, "SECTION"), (2, "TABLES"), (0, "TABLE"), (2, "LAYER"), (0, "LAYER"), (2, "Notes"), (0, "ENDTAB"), (0, "ENDSEC"),
        (0, "SECTION"), (2, "BLOCKS"), (0, "BLOCK"), (2, "Door"), (0, "TEXT"), (8, "Notes"), (1, "Inside"), (0, "ENDBLK"), (0, "ENDSEC"),
        (0, "SECTION"), (2, "ENTITIES"),
        (0, "MTEXT"), (8, "Notes"), (3, "{\\fArial|b0;Caf\u00e9} "), (1, "\\H2.5x;90%%d\\Pnext \\S1/2;"),
        (0, "INSERT"), (2, "Door"), (0, "ATTRIB"), (2, "TAG"), (1, "D-01"), (0, "SEQEND"),
        (0, "DIMENSION"), (1, "<>"), (0, "ENDSEC"), (0, "EOF"),
    ];

    private static void CheckDrawing(ExtractedDocument doc)
    {
        Assert.Contains("**Version**: AC1015 (AutoCAD 2000)", doc.Content);
        Assert.Contains("X 0 to 10, Y -1.5 to 20", doc.Content);
        var texts = Table(doc, "Type").Count == 5 && doc.Tables.Count == 4 ? doc.Tables[3].Cells : doc.Tables[^1].Cells;
        Assert.Equal(["TEXT", "Notes", "", "Door", "Inside"], texts[1]);
        Assert.Equal(["MTEXT", "Notes", "", "", "Caf\u00e9 90\u00b0 next 1/2"], texts[2]);
        Assert.Equal(["ATTRIB", "0", "TAG", "Door", "D-01"], texts[3]);
        Assert.Equal(4, texts.Count);
        var summary = doc.Metadata.Additional["dxf_summary"];
        Assert.Equal(1, summary.GetProperty("block_references").GetProperty("Door").GetInt32());
        Assert.Equal(5, summary.GetProperty("entity_count").GetInt32());
        Assert.Empty(doc.ProcessingWarnings);
    }

    [Fact]
    public void AnAsciiDrawingGivesItsTextLayersAndBlocks() =>
        CheckDrawing(Extract(Encoding.Latin1.GetBytes(string.Concat(Drawing.Select(p => $"  {p.Item1}\r\n{p.Item2}\r\n")))));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABinaryDrawingReadsTheSame(bool wideCodes)
    {
        using var file = new MemoryStream();
        file.Write("AutoCAD Binary DXF\r\n\x1a\0"u8);
        foreach (var (code, value) in Drawing)
        {
            if (wideCodes) file.Write(BitConverter.GetBytes((short)code));
            else file.WriteByte((byte)code);
            if (code is 10 or 20) file.Write(BitConverter.GetBytes(double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));
            else if (code == 70) file.Write(BitConverter.GetBytes(short.Parse(value)));
            else file.Write([.. Encoding.Latin1.GetBytes(value), 0]);
        }
        CheckDrawing(Extract(file.ToArray()));
    }

    [Fact]
    public void AMalformedGroupCodeStopsTheDrawingAndKeepsWhatCameBefore()
    {
        var doc = Extract("0\nSECTION\n2\nENTITIES\n0\nTEXT\n1\nKept\n0\nTEXT\n1\nLost\nword\nx\n"u8.ToArray());

        Assert.Contains("Kept", doc.Content);
        Assert.DoesNotContain("Lost", doc.Content);
        Assert.Contains("not a number", Assert.Single(doc.ProcessingWarnings).Message);
    }

    private static string Record(string payload, char section, int number) => payload.PadRight(72) + section + number.ToString().PadLeft(7) + "\n";

    private static string Entry(int kind, int pointer, int form, string label, int number) =>
        Record($"{kind,8}{pointer,8}", 'D', number) + Record($"{kind,8}{0,8}{0,8}{1,8}{form,8}{"",16}{label,8}", 'D', number + 1);

    [Fact]
    public void AnIgesModelGivesItsHeaderAndNotes()
    {
        string file = Record("A bracket, drawn by hand", 'S', 1)
            + Record("1H,,1H;,7Hbracket,8Hbrk.iges,3HCAD,3H1.0,32,38,6,308,15,,1.0,2,2HMM,1,", 'G', 1)
            + Record("0.01,15H20240501.101500,,,5HAdele,4HAcme,11,0,13H240502.111213;", 'G', 2)
            + Entry(110, 1, 0, "", 1) + Entry(212, 2, 0, "NOTE", 3) + Entry(406, 3, 15, "", 5)
            + Record("110,0,0,0,1,1,1;".PadRight(64) + "       1", 'P', 1)
            + Record("212,1,9,1,1,1,1.5,0,0,0,0,0,0,9HM8, 4 PLC;".PadRight(64) + "       3", 'P', 2)
            + Record("406,1,6HFlange;".PadRight(64) + "       5", 'P', 3)
            + Record("S      1G      2D      6P      3", 'T', 1);
        var doc = Extract(Encoding.ASCII.GetBytes(file));

        Assert.Equal(Mime.IgesMimeType, doc.MimeType);
        Assert.Contains("A bracket, drawn by hand", doc.Content);
        Assert.Contains("**Units**: millimeters", doc.Content);
        Assert.Equal("bracket", doc.Metadata.Title);
        Assert.Equal("Adele", Assert.Single(doc.Metadata.Authors!));
        Assert.Equal("2024-05-02T11:12:13", doc.Metadata.CreatedAt);
        Assert.Equal(["110", "Line", "1"], doc.Tables[0].Cells[1]);
        Assert.Equal(["General Note", "NOTE", "M8, 4 PLC"], doc.Tables[1].Cells[1]);
        Assert.Equal(["Property Name", "", "Flange"], doc.Tables[1].Cells[2]);
        Assert.Empty(doc.ProcessingWarnings);
    }

    [Theory]
    [InlineData("20240229", "2024-02-29")]
    [InlineData("850101.1200", "1985-01-01T12:00:00")]
    [InlineData("20230229", null)]
    [InlineData("240501.12", null)]
    public void AnIgesDateIsReadOrLeftOut(string text, string? expected) => Assert.Equal(expected, IgesExtractor.Date(text));

    private const string House = """
        ISO-10303-21;
        HEADER;
        FILE_DESCRIPTION(('View'),'2;1');
        FILE_NAME('house.ifc','2026-01-02T03:04:05',('Ada'),('Acme'),'Pre','CAD','');
        FILE_SCHEMA(('IFC4'));
        ENDSEC;
        DATA;
        /* ; a comment */
        #1=IFCPROJECT('0YvctVUKr0kugbFTf53O9L',#2,'Demo House',$,$,$,$,(#3),#4);
        #10=IFCSIUNIT(*,.LENGTHUNIT.,.MILLI.,.METRE.);
        #11=IFCBUILDING('1kTvXnbbzCWw8lcMd1dR4o',$,'Main','The \X2\00E4\X0\ block; it''s old',$);
        #20=IFCWALL('3cUkl32yn9qRSPvBJVyWYp',$,'Wall A',$,$);
        #21=IFCWALL('0LV8Pid0X3IA3jIdQ3_Kcl',$,'Wall B',$,$);
        #30=IFCPROPERTYSINGLEVALUE('FireRating',$,IFCLABEL('2HR'),$);
        #31=IFCPROPERTYSINGLEVALUE('IsExternal',$,IFCBOOLEAN(.T.),$);
        #33=IFCPROPERTYSET('3Nv2o8P7vC3eLQb5Oq0yWn',$,'Pset_Wall','Common',(#30,#31));
        #34=IFCRELDEFINESBYPROPERTIES('1x0b5zW0H9ZwZ1YJ2s2D0m',$,$,$,(#20,#21),#33);
        ENDSEC;
        END-ISO-10303-21;
        """;

    [Fact]
    public void AnIfcModelGivesItsStructureAndProperties()
    {
        var doc = Extract(Encoding.UTF8.GetBytes(House));

        Assert.Equal(Mime.IfcMimeType, doc.MimeType);
        Assert.Equal("Demo House", doc.Metadata.Title);
        Assert.Contains("LENGTHUNIT: MILLIMETRE", doc.Content);
        Assert.Equal(["IFCBUILDING", "Main", "The \u00e4 block; it's old"], Table(doc, "Type")[2]);
        var properties = Table(doc, "Element");
        Assert.Equal(["Wall A, Wall B", "Pset_Wall", "FireRating", "2HR"], properties[1]);
        Assert.Equal("true", properties[2][3]);
        Assert.Equal(2, doc.Metadata.Additional["ifc_summary"].GetProperty("element_count").GetInt32());
        Assert.Empty(doc.ProcessingWarnings);
    }

    [Fact]
    public void AStepModelJoinsAnAssemblyWithItsProducts()
    {
        var doc = Extract("""
            ISO-10303-21;
            HEADER;
            FILE_NAME('bracket.stp','',(''),(''),'','','');
            FILE_SCHEMA(('AUTOMOTIVE_DESIGN'));
            ENDSEC;
            DATA;
            #1=PRODUCT('P-1','Bracket','Mounting bracket',(#9));
            #2=PRODUCT('P-2','Bolt','',(#9));
            #3=PRODUCT_DEFINITION_FORMATION('1','',#1);
            #4=PRODUCT_DEFINITION_FORMATION('1','',#2);
            #5=PRODUCT_DEFINITION('d1','',#3,#8);
            #6=PRODUCT_DEFINITION('d2','',#4,#8);
            #7=NEXT_ASSEMBLY_USAGE_OCCURRENCE('n1','Bolt in bracket','',#5,#6,$);
            #8=(LENGTH_UNIT() NAMED_UNIT(*));
            ENDSEC;
            END-ISO-10303-21;
            """u8.ToArray());

        Assert.Equal(Mime.StepMimeType, doc.MimeType);
        Assert.Equal(["Bolt in bracket", "Bracket", "Bolt"], Table(doc, "Relation")[1]);
        Assert.Contains("1 malformed", Assert.Single(doc.ProcessingWarnings).Message);
    }

    [Fact]
    public void NestingPastTheLimitSkipsTheInstanceAndReadsTheNext()
    {
        string deep = new string('(', 100_000) + new string(')', 100_000);
        var doc = Extract(Encoding.ASCII.GetBytes($"ISO-10303-21;DATA;#1=A({deep});#2=PRODUCT('x','Kept','',$);ENDSEC;END-ISO-10303-21;"), Mime.StepMimeType);

        Assert.Contains("Kept", doc.Content);
        Assert.Contains("1 malformed", Assert.Single(doc.ProcessingWarnings).Message);
    }

    [Theory]
    [InlineData(@"\X2\00E400F6\X0\x", "\u00e4\u00f6x")]
    [InlineData(@"\X\E4\S\d", "\u00e4\u00e4")]
    [InlineData(@"a\\b\PB\c", @"a\bc")]
    [InlineData(@"\X4\0001F600\X0\", "\U0001F600")]
    [InlineData(@"\X2\00E4", "\u00e4")]
    [InlineData(@"\X2\D800\X0\", "\uFFFD")]
    [InlineData("trailing \\", "trailing \\")]
    public void StepEscapesAreDecoded(string text, string expected) => Assert.Equal(expected, Part21Reader.DecodeEscapes(text));

    [Fact]
    public void EveryTruncationOfAFileIsReadOrRefused()
    {
        string drawing = string.Concat(Drawing.Select(p => $"{p.Item1}\n{p.Item2}\n"));
        foreach (var (text, extractor, mime) in new (string, IExtractor, string)[]
            { (House, new StepExtractor(), Mime.IfcMimeType), (drawing, new DxfExtractor(), Mime.DxfMimeType) })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            for (int length = 0; length < bytes.Length; length++)
            {
                try { extractor.Extract(bytes.AsSpan(0, length), mime, new ExtractionConfig()); }
                catch (InvalidDataException) { Assert.True(length < 40); }
            }
        }
    }
}
