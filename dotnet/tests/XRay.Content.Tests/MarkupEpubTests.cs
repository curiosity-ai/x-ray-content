using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupEpubTests
{
    private static byte[] Book(string chapterHref, params (string Name, byte[] Body)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] body)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(body);
            }
            Add("META-INF/container.xml", """<container><rootfiles><rootfile full-path="p.opf"/></rootfiles></container>"""u8.ToArray());
            Add("p.opf", Encoding.UTF8.GetBytes($"""
                <package xmlns="http://www.idpf.org/2007/opf"><metadata><meta name="cover" content="cover"/></metadata><manifest>
                <item id="c" href="{chapterHref}" media-type="application/xhtml+xml"/>
                <item id="cover" href="cover.png" media-type="image/png"/></manifest><spine><itemref idref="c"/></spine></package>
                """));
            foreach (var (name, body) in files) Add(name, body);
        }
        return buffer.ToArray();
    }

    private static byte[] Chapter(string body) => Encoding.UTF8.GetBytes($"<html><body>{body}</body></html>");

    private static InternalDocument Read(byte[] epub, SecurityLimits? limits = null) =>
        new EpubExtractor().Extract(epub, "application/epub+zip", new ExtractionConfig { SecurityLimits = limits });

    private static string Text(InternalDocument doc) => string.Join("|", doc.Elements.Select(e => e.Text));

    [Fact]
    public void HtmlCharacterNamesAreRead()
    {
        var doc = Read(Book("c.xhtml", ("c.xhtml", Chapter("<p>caf&eacute;&nbsp;&mdash; R&amp;D <b>x</b></p><!-- MathML: <math/> -->"))));
        Assert.Contains("café", Text(doc));
        Assert.Contains("— R&D x", Text(doc));
        Assert.Empty(doc.ProcessingWarnings);
    }

    [Fact]
    public void AChapterIsReadInTheEncodingItDeclares()
    {
        byte[] body = Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"iso-8859-1\"?><html><body><p>crème</p></body></html>");
        Assert.Contains("crème", Text(Read(Book("c.xhtml", ("c.xhtml", body)))));
    }

    [Fact]
    public void AnEscapedNameIsFound() =>
        Assert.Contains("found", Text(Read(Book("a%3Ab%20c.xhtml", ("a:b c.xhtml", Chapter("<p>found</p>"))))));

    [Fact]
    public void AnEncryptedChapterIsSkippedWithAWarning()
    {
        byte[] Listing(string algorithm) => Encoding.UTF8.GetBytes(
            $"<encryption><EncryptedData><EncryptionMethod Algorithm=\"{algorithm}\"/><CipherData><CipherReference URI=\"c.xhtml\"/></CipherData></EncryptedData></encryption>");
        var chapter = ("c.xhtml", Chapter("<p>text</p>"));

        var doc = Read(Book("c.xhtml", chapter, ("META-INF/encryption.xml", Listing("http://www.w3.org/2001/04/xmlenc#aes256-cbc"))));
        Assert.DoesNotContain("text", Text(doc));
        Assert.Contains("1 of 1 spine items", Assert.Single(doc.ProcessingWarnings).Message);

        doc = Read(Book("c.xhtml", chapter, ("META-INF/encryption.xml", Listing("http://www.idpf.org/2008/embedding"))));
        Assert.Contains("text", Text(doc));
    }

    [Fact]
    public void ACoverABookShowsIsListedOnce()
    {
        var cover = ("cover.png", new byte[] { 1, 2, 3 });
        Assert.Single(Read(Book("c.xhtml", cover, ("c.xhtml", Chapter("<p>a</p><img src=\"cover.png\" alt=\"Front\"/>")))).Images);
        Assert.Equal("Cover", Assert.Single(Read(Book("c.xhtml", cover, ("c.xhtml", Chapter("<p>a</p>")))).Images).Description);
    }

    [Fact]
    public void TheDeclaredSizesOfTheMembersAreChecked() => Assert.Throws<SecurityException>(() =>
        Read(Book("c.xhtml", ("c.xhtml", Chapter("<p>a</p>"))), new SecurityLimits { MaxArchiveSize = 100 }));

    [Fact]
    public void ADeepChapterKeepsItsText()
    {
        string body = string.Concat(Enumerable.Repeat("<div>", 30_000)) + "core" + string.Concat(Enumerable.Repeat("</div>", 30_000));
        var doc = Read(Book("c.xhtml", ("c.xhtml", Chapter(body))));
        Assert.Contains("core", Text(doc));
        Assert.Contains("nested deeper", Assert.Single(doc.ProcessingWarnings).Message);
    }

    [Fact]
    public void ADeepOutlineIsRefusedAndOneWithinTheLimitKeepsItsLevels()
    {
        string Outline(int depth) => "<opml><body>" + string.Concat(Enumerable.Repeat("<outline text=\"x\">", depth))
            + string.Concat(Enumerable.Repeat("</outline>", depth)) + "</body></opml>";
        InternalDocument ReadOpml(int depth) =>
            new OpmlExtractor().Extract(Encoding.UTF8.GetBytes(Outline(depth)), "text/x-opml", new ExtractionConfig());

        Assert.Throws<SecurityException>(() => ReadOpml(20_000));
        Assert.All(ReadOpml(600).Elements.Skip(5), e => Assert.Equal(6, e.Kind.Level));
    }
}
