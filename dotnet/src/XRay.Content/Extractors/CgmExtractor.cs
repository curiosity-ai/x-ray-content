// Computer Graphics Metafile extractor. No Rust source: this format is an X-Ray addition beyond
// upstream xberg, which has no extractor for it.
//
// The file is read by the X-Ray.Cgm package (namespace `XRay.Cgm`, written from ISO/IEC 8632), which is
// pure managed with no dependencies. Only what the drawing says is used; nothing is rendered.

using System.Text.Json;
using XRay.Cgm;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// CGM extractor (<c>.cgm</c>): the text of each picture line by line, its named layers and
/// objects as a list, and the facts of the file as metadata.
/// </summary>
/// <remarks>
/// The title is the file name, because the name inside a metafile is usually the name of the program
/// that wrote it; that one goes into <see cref="Metadata.Additional"/>. A metafile of several pictures
/// has a heading and a page per picture. Links of objects become <see cref="ExtractedUri"/>s.
/// </remarks>
public sealed class CgmExtractor : IExtractor
{
    public const string MimeType = "image/cgm";

    public IEnumerable<string> SupportedMimeTypes => new[] { MimeType, "image/x-cgm", "application/cgm", "application/x-cgm" };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        CgmDocument document;
        try
        {
            document = CgmDocument.Load(content.ToArray(), cancellationToken: Cancel.Token);
        }
        catch (CgmFormatException e)
        {
            throw new InvalidDataException($"cgm parse failed: {e.Message}", e);
        }

        var builder = new InternalDocumentBuilder("cgm");
        var title = config.SourceName is { Length: > 0 } name ? Path.GetFileNameWithoutExtension(name) : null;
        if (title is not null) builder.PushTitle(title, null, null);

        bool several = document.Pictures.Count > 1;
        foreach (var picture in document.Pictures)
        {
            uint page = (uint)picture.Index + 1;
            if (several) builder.PushHeading(2, picture.Name.Length > 0 ? picture.Name : $"Picture {page}", page, null);
            WritePicture(builder, picture, page);
        }

        foreach (var warning in document.Warnings)
            builder.AddWarning(new ProcessingWarning { Source = "cgm", Message = warning });

        var doc = builder.Build();
        doc.MimeType = mimeType;
        doc.Metadata = BuildMetadata(document, title);
        return doc;
    }

    private static void WritePicture(InternalDocumentBuilder builder, CgmPicture picture, uint page)
    {
        foreach (var line in picture.GetText().Split('\n'))
        {
            Cancel.ThrowIfRequested();
            if (line.Trim() is { Length: > 0 } text) builder.PushParagraph(text, new(), page, null);
        }

        var objects = new List<string>();
        foreach (var structure in picture.AllStructures())
        {
            Cancel.ThrowIfRequested();
            if (Describe(structure) is { } description) objects.Add(description);
            foreach (var link in structure.Links)
            {
                builder.PushUri(new ExtractedUri
                {
                    Url = link.Uri,
                    Label = link.Title.Length > 0 ? link.Title : structure.Name ?? structure.ScreenTip,
                    Page = page,
                    Kind = UriKind.Hyperlink,
                });
            }
        }

        if (objects.Count == 0) return;
        builder.PushList(false);
        foreach (var item in objects.Distinct(StringComparer.Ordinal)) builder.PushListItem(item, false, new(), page, null);
        builder.EndList();
    }

    /// <summary>What an object is called and what its tooltip and description say; null for one that says nothing.</summary>
    private static string? Describe(CgmStructure structure)
    {
        var parts = new[] { structure.Name, structure.ScreenTip, structure.Description }
            .Select(p => p?.Trim()).Where(p => p is { Length: > 0 }).Distinct(StringComparer.Ordinal).ToList();
        return parts.Count > 0 ? string.Join(": ", parts) : null;
    }

    private static Metadata BuildMetadata(CgmDocument document, string? title)
    {
        var metadata = new Metadata { Title = title };
        Add("cgm_version", document.Version);
        Add("encoding", document.Encoding == CgmEncoding.ClearText ? "clear text" : "binary");
        Add("picture_count", document.Pictures.Count);
        if (document.Name.Length > 0) Add("metafile_name", document.Name);
        if (document.Description.Length > 0) Add("metafile_description", document.Description);
        if (document.Fonts.Count > 0) Add("fonts", document.Fonts);
        return metadata;

        void Add<T>(string key, T value) => metadata.Additional[key] = JsonSerializer.SerializeToElement(value, Json.Options);
    }
}
