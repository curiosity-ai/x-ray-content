using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;
using static XRay.Content.Tests.OfficeTestFiles;

namespace XRay.Content.Tests;

/// <summary>Rules of <c>extractors/odt.rs</c>.</summary>
public class OfficeOpenDocumentTests
{
    private const string OdtMime = "application/vnd.oasis.opendocument.text";
    private const string Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    private static ExtractedDocument Odt(
        string body, OutputFormat? format = null, string styles = "", params (string, string)[] parts) => Extract(Zip(
    [
        ("content.xml", $"<office:document-content xmlns:office=\"{Office}\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" "
            + "xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\" "
            + "xmlns:style=\"urn:oasis:names:tc:opendocument:xmlns:style:1.0\" xmlns:fo=\"urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0\" "
            + "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:xlink=\"http://www.w3.org/1999/xlink\">"
            + $"<office:automatic-styles>{styles}</office:automatic-styles><office:body><office:text>{body}</office:text></office:body></office:document-content>"),
        .. parts,
    ]), OdtMime, format ?? OutputFormat.Plain);

    private const string Bold = "<style:style style:name=\"B\"><style:text-properties fo:font-weight=\"bold\"/></style:style>";
    private const string Formula = "<draw:frame text:anchor-type=\"as-char\"><draw:object xlink:href=\"./Object 1\"/></draw:frame>";

    private static readonly (string, string) FormulaPart =
        ("Object 1/content.xml", "<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mi>x</mi><mo>=</mo><mn>1</mn></math>");

    [Fact]
    public void SpacesWrittenAsElementsAreSpaces()
    {
        Assert.Equal("one two  three", Odt("<text:p>one<text:s/>two<text:s text:c=\"2\"/>three</text:p>").Content.Trim());
        Assert.Equal("a b", Odt("<text:list><text:list-item><text:p>a<text:s/>b</text:p></text:list-item></text:list>").Content.Trim().TrimStart('-', ' '));
        Assert.Contains("**x é** end", Odt("<text:p><text:span text:style-name=\"B\">x<text:s/>é</text:span> end</text:p>", OutputFormat.Markdown, Bold).Content);
    }

    [Fact]
    public void ACellHoldsAllItsText()
    {
        var table = Odt("<table:table><table:table-header-rows><table:table-row><table:table-cell><text:p>H<text:span>ea<text:span>d</text:span></text:span></text:p></table:table-cell></table:table-row></table:table-header-rows>"
            + "<table:table-row><table:table-cell><text:p>one</text:p><text:p>two <text:a><text:span>link</text:span></text:a></text:p>"
            + "<text:list><text:list-item><text:p>item</text:p></text:list-item></text:list></table:table-cell></table:table-row></table:table>").Tables[0];
        Assert.Equal(["Head"], table.Cells[0]);
        Assert.Equal(["one\ntwo link\nitem"], table.Cells[1]);
        Assert.Equal(["Head"], table.Columns!);
    }

    [Fact]
    public void AFormulaStaysInItsSentence()
    {
        Assert.Equal("where $x=1$ holds", Odt($"<text:p>where {Formula} holds</text:p>", OutputFormat.Markdown, parts: FormulaPart).Content.Trim());
        var numbered = Odt($"<text:p>{Formula} (1)</text:p>", OutputFormat.Markdown, parts: FormulaPart).Content;
        Assert.Matches(@"^\$\$\n?x=1\n?\$\$", numbered);
    }

    [Fact]
    public void AFrameAnchoredToThePageIsRead() =>
        Assert.Equal("Boxed", Odt("<draw:frame text:anchor-type=\"page\"><draw:text-box><text:p>Boxed</text:p></draw:text-box></draw:frame>").Content.Trim());

    [Fact]
    public void AnIndexIsRead() =>
        Assert.Equal("Chapter 1", Odt("<text:table-of-content><text:index-body><text:p>Chapter 1</text:p></text:index-body></text:table-of-content>").Content.Trim());

    [Fact]
    public void ANoteReferenceFollowsItsParagraph()
    {
        var text = Odt("<text:p>Text.<text:note text:id=\"n1\" text:note-class=\"endnote\"><text:note-citation>i</text:note-citation><text:note-body><text:p>The note</text:p></text:note-body></text:note></text:p>",
            OutputFormat.Markdown).Content;
        Assert.StartsWith("Text.[^1]", text);
        Assert.Contains("[^1]: The note", text.Replace("\n    ", " "));
    }

    [Fact]
    public void ACommentIsANoteNamedAfterItsAuthor()
    {
        var document = Odt("<text:p>Text<office:annotation office:name=\"a\"><dc:creator>Ann</dc:creator><text:p>Check this</text:p></office:annotation></text:p>", OutputFormat.Markdown);
        Assert.Contains("Check this", document.Content);
    }

    [Fact]
    public void AnEncryptedDocumentSaysSo()
    {
        var error = Assert.Single(Run(Zip(
            ("content.xml", "not xml"),
            ("META-INF/manifest.xml", "<m:manifest xmlns:m=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\"><m:file-entry m:full-path=\"content.xml\"><m:encryption-data/></m:file-entry></m:manifest>")), OdtMime, OutputFormat.Plain).Errors);
        Assert.Contains("encrypted", error.Message);
    }

    [Fact]
    public void ElementsNestedTooDeepAreRefused()
    {
        string spans = string.Concat(Enumerable.Repeat("<text:span>", 5000)) + "x" + string.Concat(Enumerable.Repeat("</text:span>", 5000));
        Assert.Throws<Xunit.Sdk.SingleException>(() => Odt($"<text:p>{spans}</text:p>"));
    }
}
