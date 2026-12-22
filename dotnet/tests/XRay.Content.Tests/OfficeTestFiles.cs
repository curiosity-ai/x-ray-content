using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Small packages written by the Office tests, and one call to extract them.</summary>
internal static class OfficeTestFiles
{
    public const string DocxMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private const string Namespaces =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" "
        + "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\" "
        + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" "
        + "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" "
        + "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" "
        + "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\"";

    public static byte[] Zip(params (string Name, string Content)[] parts)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in parts)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        return stream.ToArray();
    }

    /// <summary>A WordprocessingML part: <paramref name="xml"/> inside a <c>w:</c> root element.</summary>
    public static string WordPart(string root, string xml) => $"<w:{root} {Namespaces}>{xml}</w:{root}>";

    /// <summary>A package with this body and, beside it, these parts.</summary>
    public static byte[] Docx(string body, params (string Name, string Content)[] parts) =>
        Zip([("word/document.xml", WordPart("document", $"<w:body>{body}</w:body>")), .. parts]);

    public static string Relationships(params (string Id, string Type, string Target)[] relationships) =>
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + string.Concat(relationships.Select(r =>
            $"<Relationship Id=\"{r.Id}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{r.Type}\" Target=\"{r.Target}\"/>"))
        + "</Relationships>";

    public static string Paragraph(string text, string properties = "") =>
        $"<w:p><w:pPr>{properties}</w:pPr><w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";

    public static ExtractedDocument Extract(byte[] file, string mimeType, OutputFormat format, SecurityLimits? limits = null) =>
        Assert.Single(Run(file, mimeType, format, limits).Results);

    public static ExtractionResult Run(byte[] file, string mimeType, OutputFormat format, SecurityLimits? limits = null) =>
        new Extractor().Extract(ExtractInput.FromBytes(file, mimeType),
            new ExtractionConfig { OutputFormat = format, SecurityLimits = limits });
}
