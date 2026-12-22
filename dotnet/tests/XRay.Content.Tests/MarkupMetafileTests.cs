using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Core.Ocr;
using XRay.Content.Internal.Imaging;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>Text of EMF and WMF pictures (<c>extraction/metafile</c>).</summary>
public class MarkupMetafileTests
{
    private static byte[] Words(params int[] values) => values.SelectMany(v => BitConverter.GetBytes((ushort)v)).ToArray();
    private static byte[] Longs(params uint[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();

    private static byte[] WmfRecord(int function, params byte[] body)
    {
        byte[] padded = body.Length % 2 == 0 ? body : [.. body, 0];
        return [.. Longs((uint)(3 + padded.Length / 2)), .. Words(function), .. padded];
    }

    private static byte[] Wmf(params byte[][] records)
    {
        byte[] body = [.. records.SelectMany(r => r), .. WmfRecord(0)];
        return [.. Words(1, 9, 0x300), .. Longs((uint)(18 + body.Length) / 2), .. Words(4), .. Longs(20), .. Words(0), .. body];
    }

    private static byte[] TextOut(string text) => WmfRecord(0x0521, [.. Words(text.Length), .. Encoding.Latin1.GetBytes(text.PadRight(text.Length + text.Length % 2)), .. Words(0, 0)]);
    private static byte[] Font(byte charset) => WmfRecord(0x02FB, [.. Words(0, 0, 0, 0, 0), 0, 0, 0, charset, 0, 0, 0, 0]);

    private static byte[] Emf(params byte[][] records)
    {
        byte[] end = Longs(14, 20, 0, 0, 20);
        int total = 88 + records.Sum(r => r.Length) + end.Length;
        byte[] header = new byte[88];
        Longs(1, 88).CopyTo(header, 0);
        " EMF"u8.CopyTo(header.AsSpan(40));
        Longs((uint)total, (uint)records.Length + 2).CopyTo(header, 48);
        header[56] = 4;
        return [.. header, .. records.SelectMany(r => r), .. end];
    }

    private static byte[] ExtTextOutW(string text)
    {
        byte[] chars = Encoding.Unicode.GetBytes(text.Length % 2 == 0 ? text : text + "\0");
        byte[] head = new byte[76];
        Longs(84, (uint)(76 + chars.Length)).CopyTo(head, 0);
        Longs((uint)text.Length, 76, 0).CopyTo(head, 44);
        return [.. head, .. chars];
    }

    private static MetafileText Read(byte[] data) =>
        MetafileText.Read(data, "", SecurityBudget.Default(), new SecurityLimits());

    [Fact]
    public void TextRecordsAreReadInOrder()
    {
        Assert.Equal("First\nSecond", Read(Wmf(TextOut("First"), TextOut("Second"))).Text);
        Assert.Equal("Größe\nµm", Read(Emf(ExtTextOutW("Größe"), ExtTextOutW("µm"))).Text);
    }

    [Fact]
    public void TextOfAFontWithAnotherCharacterSetIsReportedNotGuessed()
    {
        var text = Read(Wmf(Font(2), WmfRecord(0x012D, Words(0)), TextOut("abc"), Font(0), WmfRecord(0x012D, Words(1)), TextOut("kept")));
        Assert.Equal("kept", text.Text);
        Assert.True(text.Incomplete);
    }

    [Fact]
    public void AMalformedRecordIsAnInvalidDataException()
    {
        byte[] file = Wmf(TextOut("First"));
        for (int length = 0; length < file.Length; length++)
            Assert.Throws<InvalidDataException>(() => MetafileText.Read(file[..length], "wmf", SecurityBudget.Default(), new SecurityLimits()));
    }

    [Fact]
    public void APictureInADocumentIsReadWithoutARecognizer()
    {
        var doc = new InternalDocument("test");
        var builder = new InternalDocumentBuilder("test");
        builder.PushParagraph("Before", new(), null, null);
        builder.PushImage(null, new ExtractedImage { Data = Wmf(TextOut("Label")), Format = "wmf" }, null, null);
        builder.PushParagraph("After", new(), null, null);
        doc = builder.Build();
        OcrProcessor.Process(doc, default, "application/rtf",
            new ExtractionConfig { Ocr = new OcrOptions { Mode = OcrMode.AllImages } }, _ => throw new InvalidOperationException("no engine is needed"));
        string text = Derive.DeriveExtractionResult(doc, false, OutputFormat.Plain).Content;
        Assert.True(text.IndexOf("Before") < text.IndexOf("Label") && text.IndexOf("Label") < text.IndexOf("After"), text);
    }

    [Theory]
    [InlineData("<a>Fish & chips</a>")]
    [InlineData("<a>x<!-- open</a>")]
    [InlineData("<a>x</a")]
    public void XmlThatDoesNotParseIsReadAsText(string xml)
    {
        var doc = new Extractor().Extract(ExtractInput.FromBytes(Encoding.UTF8.GetBytes(xml), "application/xml"), new()).Results[0];
        Assert.Equal(xml, doc.Content.Trim());
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "parse-fallback");
    }
}
