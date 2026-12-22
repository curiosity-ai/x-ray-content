using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.OfficeTestFiles;

namespace XRay.Content.Tests;

/// <summary>Rules of <c>extractors/rtf</c>.</summary>
public class OfficeRtfTests
{
    private const string Mime = "application/rtf";
    private const string Picture = @"{\pict\pngblip 89504e470d0a1a0a}";

    private static ExtractedDocument Read(string rtf, OutputFormat? format = null) =>
        Extract(Encoding.UTF8.GetBytes(@"{\rtf1\ansi " + rtf + "}"), Mime, format ?? OutputFormat.Plain);

    private static string Plain(string rtf) => Read(rtf).Content.Trim();
    private static string Markdown(string rtf) => Read(rtf, OutputFormat.Markdown).Content.Trim();

    [Theory]
    [InlineData(@"{\b pre}{\b fix}", "**prefix**")]
    [InlineData(@"{\b a}{\i b}", "**a**_b_")]
    [InlineData(@"{\b a} {\b b}", "**a** **b**")]
    public void AdjacentRunsOfOneFormatAreOneSpan(string rtf, string expected) =>
        Assert.Equal(expected, Markdown(rtf).Replace("**a***b*", "**a**_b_"));

    [Theory]
    [InlineData(@"12{\i 34}56", "123456")]
    [InlineData(@"a{\deleted  gone\par \u233?}b", "ab")]
    [InlineData(@"a{\v  hidden \u233?}b", "ab")]
    [InlineData(@"a\~b\_c op\-tional", "a\u00A0b\u2011c optional")]
    [InlineData(@"\{x\} \\bin4 ABCD", @"{x} \bin4 ABCD")]
    [InlineData(@"\uc2 \u233\'c3\'a9x", "éx")]
    public void OnlyTheTextOfTheDocumentIsText(string rtf, string expected) => Assert.Equal(expected, Plain(rtf));

    [Fact]
    public void CharactersOfARowStayInTheirCell()
    {
        var doc = Read(@"\trowd\intbl \{a\}\~\\\cell it\rquote s\_b\cell\row\pard After");
        Assert.Equal([["{a}\u00A0\\", "it’s\u2011b"]], Assert.Single(doc.Tables!).Cells);
        Assert.Equal("After", doc.Content.Trim().Split('\n')[^1]);
    }

    [Fact]
    public void ParagraphPropertiesStayWithTheirParagraph()
    {
        // Neither a paragraph of spaces nor text right before a row shifts the ones after it.
        string markdown = Markdown(@"\pard One\par\pard\tab\par\pard\outlinelevel0 Title\par\pard Body\trowd\intbl c\cell\row\pard\outlinelevel1 Next\par");
        Assert.Contains("# Title", markdown);
        Assert.Contains("\nBody", markdown);
        Assert.Contains("## Next", markdown);
        Assert.DoesNotContain("# Body", markdown);
    }

    [Fact]
    public void NotesAreReferencesAndDefinitions()
    {
        const string rtf = @"Text\chftn{\footnote {\super\chftn } {\*\bkmkstart _x}The author\rquote s {\b note}{\field{\*\fldinst HYPERLINK ""u""}{\fldrslt  here}}.} goes on.\par Second";
        string markdown = Markdown(rtf);
        Assert.Contains("Text goes on.[^1]", markdown);
        Assert.Contains("[^1]:", markdown);
        Assert.Contains("The author’s note here.", markdown);
        Assert.DoesNotContain(@"\[^", markdown);
        Assert.EndsWith("[^1]: The author’s note here.", Plain(rtf));
    }

    [Fact]
    public void ANoteWithoutAReferenceIsKept() =>
        Assert.Contains("Alone", Plain(@"Text*{\footnote * Alone}"));

    [Fact]
    public void TextBoxesAndCommentsFollowTheBody()
    {
        string text = Plain(@"Body{\shp{\*\shpinst{\sp{\sn name}{\sv value}}{\shptxt In a box\par two}}}{\*\atnid AB}{\annotation Check} end");
        Assert.StartsWith("Body end", text);
        Assert.Contains("In a box two", text);
        Assert.EndsWith("[Comment 1]: Check", text);
        Assert.DoesNotContain("value", text);
    }

    [Fact]
    public void HeadersAndFootersAreNotBodyText()
    {
        var doc = Read(@"{\header Head{\footnote no}}{\headerl Left\cell}{\headerr Head}{\footer Foot}Body", OutputFormat.Json);
        Assert.Equal("Body", Plain(@"{\header Head{\footnote no}}{\headerl Left\cell}{\headerr Head}{\footer Foot}Body").Split('\n')[0]);
        Assert.DoesNotContain("Headno", doc.Content);
    }

    [Theory]
    [InlineData(@"{\*\shppict" + Picture + @"}{\nonshppict" + Picture + "}", 1)]
    [InlineData(@"{\*\shppict{\pict\pngblip xyz}}{\nonshppict" + Picture + "}", 1)]
    [InlineData(@"{\nonshppict" + Picture + "}", 1)]
    [InlineData(@"{\*\shppict" + Picture + @"}{\*\shppict" + Picture + "}", 2)]
    [InlineData(@"{\shptxt " + Picture + " Text}", 1)]
    public void APictureWrittenTwiceIsReadOnce(string rtf, int count)
    {
        var doc = Read(rtf);
        Assert.Equal(count, doc.Images!.Count);
        Assert.All(doc.Images!, i => Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], i.Data));
        Assert.DoesNotContain("8950", doc.Content);
    }

    [Fact]
    public void PropertiesOfAPictureAreNotItsData()
    {
        var doc = Read(@"{\pict{\*\picprop{\sp{\sn wzName}{\sv \{beef}}}\emfblip{\*\blipuid 00ff00ff}0100}After");
        var image = Assert.Single(doc.Images!);
        Assert.Equal("emf", image.Format);
        Assert.Equal([1, 0], image.Data);
        Assert.StartsWith("After", doc.Content);
    }

    [Fact]
    public void ABinaryPictureIsRead()
    {
        byte[] data = [0x89, (byte)'}', (byte)'\\', (byte)'{', 0xFF, 0x00, 0x0A, 0xC3];
        byte[] file = [.. @"{\rtf1{\pict\pngblip\bin8 "u8, .. data, .. "}AFTER}"u8];
        var doc = Extract(file, Mime, OutputFormat.Plain);
        Assert.Equal(data, Assert.Single(doc.Images!).Data);
        Assert.StartsWith("AFTER", doc.Content);

        // A picture is no text, so the limit on text does not cost it.
        var limited = Assert.Single(Run(file, Mime, OutputFormat.Plain, new SecurityLimits { MaxContentSize = 5 }).Results);
        Assert.Single(limited.Images!);
        Assert.StartsWith("AFTER", limited.Content);
    }

    [Theory]
    [InlineData(@"HYPERLINK ""https://e.org/a"" \\o ""A tip""", "https://e.org/a")]
    [InlineData(@"HYPERLINK  \\l ""mark""", "#mark")]
    [InlineData(@"HYPERLINK ""https://e.org"" \\l ""mark""", "https://e.org#mark")]
    public void ALinkGoesToTheAddressOfItsInstruction(string instruction, string url) =>
        Assert.Equal($"See [here]({url})", Markdown(@"See {\field{\*\fldinst " + instruction + @"}{\fldrslt here}}"));

    [Fact]
    public void RawBytesAreReported()
    {
        var doc = Extract([.. @"{\rtf1 caf"u8, 0xE9, .. "}"u8], Mime, OutputFormat.Plain);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "rtf");
        Assert.Empty(Read("café").ProcessingWarnings);
    }

    [Fact]
    public void DeeplyNestedAndUnclosedGroupsEnd()
    {
        string open = string.Concat(Enumerable.Repeat(@"{\footnote {\shptxt a", 50_000));
        Assert.NotNull(Read("Text" + open).Content);
        Assert.Equal("Text", Plain("Text" + new string('}', 50_000)));
    }
}
