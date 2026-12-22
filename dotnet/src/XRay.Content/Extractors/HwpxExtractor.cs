// Ported from Rust `crates/xberg/src/extractors/hwpx.rs` and the `unhwp` crate's HWPX path
// (container.rs / section.rs / styles.rs / mod.rs). Self-contained: parses the ZIP-based
// Hangul OWPML container directly with System.IO.Compression + System.Xml.Linq. The sections are
// read by Internal/Hwp/HwpxBody.

using XRay.Content.Internal.Archive;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Hwp;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>Extractor for Hangul Word Processor XML (.hwpx) files.</summary>
public sealed class HwpxExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/haansofthwpx", "application/hwp+zip" };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var limits = config.SecurityLimits ?? new SecurityLimits();
        using var archive = new ZipPackage(content.ToArray(), config.SecurityLimits);

        var builder = new InternalDocumentBuilder("hwpx");
        builder.SetMimeType(mimeType);

        string? Read(string path) =>
            archive.GetEntry(path)?.TryReadAll() is { } part ? Decode(part) : null;

        // Metadata and the section list come from Contents/content.hpf (OPF).
        string? contentHpf = Read("Contents/content.hpf");
        var meta = ParseMetadata(contentHpf);

        var styles = new HwpxStyles(ParseOptional(Read("Contents/header.xml"), limits));
        var body = new HwpxBody(archive, builder, styles, limits);
        var sections = ListSections(archive, contentHpf);
        foreach (var path in sections)
        {
            // One section over a limit costs that section, unless it is the only one.
            var data = sections.Count == 1 ? archive.GetEntry(path)?.ReadAll() : archive.GetEntry(path)?.TryReadAll();
            if (data is null) continue;
            body.ReadSection(XmlLimits.Parse(Decode(data), LoadOptions.PreserveWhitespace, limits).Root!);
        }
        body.Finish();

        var doc = builder.Build();
        doc.Metadata = meta;
        return doc;
    }

    // ── metadata ────────────────────────────────────────────────────────────

    private static Metadata ParseMetadata(string? hpf)
    {
        var m = new Metadata { DocumentVersion = "HWPX" };
        if (hpf is null) return m;

        XDocument doc;
        try { doc = Cancel.ParseXml(hpf); }
        catch (Exception) when (Cancel.NotCancelling) { return m; }

        string? title = null, creator = null, subject = null, date = null, modified = null, generator = null;
        var keywords = new List<string>();

        foreach (var el in doc.Descendants())
        {
            string name = el.Name.LocalName;
            string val = el.Value.Trim();
            switch (name)
            {
                case "title": if (val.Length > 0) title = val; break;
                case "creator": if (val.Length > 0) creator = val; break;
                case "description": if (val.Length > 0) subject = val; break;
                case "date": if (val.Length > 0) date = val; break;
                case "modified": if (val.Length > 0) modified = val; break;
                case "generator": if (val.Length > 0) generator = val; break;
                case "subject":
                case "keywords":
                    foreach (var kw in val.Split(',', ';', '|'))
                    {
                        string t = kw.Trim();
                        if (t.Length > 0 && !keywords.Contains(t)) keywords.Add(t);
                    }
                    break;
            }
        }

        if (title is not null) m.Title = title;
        if (creator is not null) m.Authors = new List<string> { creator };
        if (subject is not null) m.Subject = subject;
        if (keywords.Count > 0) m.Keywords = keywords;
        if (date is not null) m.CreatedAt = date;
        if (modified is not null) m.ModifiedAt = modified;
        if (generator is not null)
            m.Additional["creator_app"] = JsonSerializer.SerializeToElement(generator);
        return m;
    }

    // ── section listing ──────────────────────────────────────────────────────

    private static List<string> ListSections(ZipPackage archive, string? hpf)
    {
        var sections = new List<string>();

        if (hpf is not null)
        {
            try
            {
                var doc = Cancel.ParseXml(hpf);
                var manifest = new Dictionary<string, string>(StringComparer.Ordinal);
                var spine = new List<string>();
                foreach (var el in doc.Descendants())
                {
                    switch (el.Name.LocalName)
                    {
                        case "item":
                            string? id = el.Attribute("id")?.Value;
                            string? href = el.Attribute("href")?.Value;
                            if (id is not null && href is not null) manifest[id] = href;
                            break;
                        case "itemref":
                            string? idref = el.Attribute("idref")?.Value;
                            if (idref is not null) spine.Add(idref);
                            break;
                    }
                }
                foreach (var idref in spine)
                    if (manifest.TryGetValue(idref, out var href)
                        && href.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        && href.ToLowerInvariant().Contains("section"))
                        sections.Add(href);
            }
            catch (Exception) when (Cancel.NotCancelling) { /* fall through to scan */ }
        }

        if (sections.Count == 0)
        {
            foreach (var entry in archive.Entries)
                if (entry.FullName.StartsWith("Contents/section", StringComparison.Ordinal)
                    && entry.FullName.EndsWith(".xml", StringComparison.Ordinal))
                    sections.Add(entry.FullName);
            // By number: section10 follows section9.
            sections.Sort((x, y) => SectionNumber(x) != SectionNumber(y)
                ? SectionNumber(x).CompareTo(SectionNumber(y))
                : string.CompareOrdinal(x, y));
        }

        if (sections.Count == 0)
            throw new InvalidDataException("HWPX archive has no section files");
        return sections;
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static int SectionNumber(string path) =>
        int.TryParse(Path.GetFileNameWithoutExtension(path)["section".Length..], out int number) ? number : int.MaxValue;

    /// <summary>The header part only adds styles; one that cannot be read leaves the text without them.</summary>
    private static XDocument? ParseOptional(string? xml, SecurityLimits limits)
    {
        if (xml is null) return null;
        try { return XmlLimits.Parse(xml, LoadOptions.None, limits); }
        catch (System.Xml.XmlException) { return null; }
    }

    private static string Decode(byte[] data)
    {
        using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
