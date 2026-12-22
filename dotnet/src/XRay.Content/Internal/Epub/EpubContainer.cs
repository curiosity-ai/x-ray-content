// Ported from crates/xberg/src/extractors/epub/parsing.rs
// EPUB ZIP archive and container.xml / href-resolution utilities.

using XRay.Content.Core;
using XRay.Content.Types;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace XRay.Content.Internal.Epub;

/// <summary>Raised for fatal EPUB parsing failures (mirrors Rust `XbergError::Parsing`).</summary>
public sealed class EpubParseException : Exception
{
    public EpubParseException(string message) : base(message) { }
}

/// <summary>A resolved, package-relative href plus an optional fragment. Mirrors Rust `CanonicalHref`.</summary>
public readonly struct CanonicalHref
{
    public string Path { get; }
    public string? Fragment { get; }
    public CanonicalHref(string path, string? fragment)
    {
        Path = path;
        Fragment = fragment;
    }
}

/// <summary>Low-level container/ZIP/href helpers for EPUB extraction.</summary>
internal static class EpubContainer
{
    /// <summary>Parse container.xml to find the OPF (rootfile full-path). Mirrors `parse_container_xml`.</summary>
    public static string ParseContainerXml(string xml, SecurityLimits? limits = null)
    {
        XDocument doc;
        try
        {
            doc = XmlLimits.Parse(xml, LoadOptions.PreserveWhitespace, limits);
        }
        catch (Exception e) when (Cancel.NotCancelling)
        {
            throw new EpubParseException($"Failed to parse container.xml: {e.Message}");
        }

        foreach (var node in doc.Descendants())
        {
            if (node.Name.LocalName == "rootfile")
            {
                var fullPath = node.Attribute("full-path")?.Value;
                if (fullPath is not null)
                    return fullPath;
            }
        }

        throw new EpubParseException("No rootfile found in container.xml");
    }

    /// <summary>Most bytes read of one member. Ports <c>MAX_EPUB_MEMBER_SIZE</c>.</summary>
    private const long MaxMemberSize = 16 * 1024 * 1024;

    /// <summary>
    /// A member by its path. A manifest writes its hrefs as URLs, so the path arrives decoded; a package whose
    /// entry name holds a literal <c>%</c> needs the name as written.
    /// </summary>
    private static ZipArchiveEntry? Find(ZipArchive archive, string path) =>
        archive.GetEntry(path) ?? archive.GetEntry(Uri.EscapeDataString(path).Replace("%2F", "/"));

    /// <summary>
    /// Read a text member in the encoding it declares. Throws when it is missing or is not text: an encrypted or
    /// binary member must not read as replacement characters. Mirrors `read_file_from_zip`.
    /// </summary>
    public static string ReadFileFromZip(ZipArchive archive, string path)
    {
        var entry = Find(archive, path) ?? throw new EpubParseException($"File not found in EPUB: {path}");
        byte[] bytes;
        try { bytes = ZipBombValidator.ReadBounded(entry, MaxMemberSize); }
        catch (Exception e) when (Cancel.NotCancelling) { throw new EpubParseException($"Failed to read file from EPUB: {e.Message}"); }

        var decoded = SourceText.DecodeXml(bytes);
        return decoded.Lossy
            ? throw new EpubParseException("Failed to decode file from EPUB: the bytes are not valid text in the declared encoding")
            : decoded.Text;
    }

    /// <summary>Read a binary entry from the ZIP, or an empty array if missing/unreadable.</summary>
    public static byte[] ReadBytesFromZip(ZipArchive archive, string path)
    {
        if (Find(archive, path) is not { } entry) return [];
        try { return ZipBombValidator.ReadBounded(entry, MaxMemberSize); }
        catch (Exception) when (Cancel.NotCancelling) { return []; }
    }

    /// <summary>
    /// The members <c>META-INF/encryption.xml</c> encrypts. Font obfuscation is no encryption: a package that
    /// lists only that reads like any other. Mirrors `parse_encrypted_members`.
    /// </summary>
    public static HashSet<string> EncryptedMembers(ZipArchive archive, SecurityLimits? limits, List<ProcessingWarning> warnings)
    {
        var encrypted = new HashSet<string>(StringComparer.Ordinal);
        const string listing = "META-INF/encryption.xml";
        if (archive.GetEntry(listing) is null) return encrypted;
        XDocument doc;
        try { doc = XmlLimits.Parse(EpubContent.NormalizeXhtml(ReadFileFromZip(archive, listing)), LoadOptions.None, limits); }
        catch (Exception e) when (Cancel.NotCancelling)
        {
            warnings.Add(new ProcessingWarning
            {
                Source = "epub",
                Message = $"{listing} could not be read ({e.Message}); encrypted members are not detected",
            });
            return encrypted;
        }

        foreach (var data in doc.Descendants().Where(n => n.Name.LocalName == "EncryptedData"))
        {
            string? algorithm = data.Descendants().FirstOrDefault(n => n.Name.LocalName == "EncryptionMethod")?.Attribute("Algorithm")?.Value;
            if (algorithm is "http://www.idpf.org/2008/embedding" or "http://ns.adobe.com/pdf/enc#RC") continue;
            foreach (var reference in data.Descendants().Where(n => n.Name.LocalName == "CipherReference"))
                if (reference.Attribute("URI")?.Value is { } uri && TryResolvePath("", uri, out var member, out _)) encrypted.Add(member.Path);
        }
        return encrypted;
    }

    private static (string Path, string? Fragment) SplitHref(string href)
    {
        int hash = href.IndexOf('#');
        if (hash < 0) return (href, null);
        return (href.Substring(0, hash), href.Substring(hash + 1));
    }

    /// <summary>
    /// Resolve an EPUB href relative to the OPF directory. Returns false (with an error message)
    /// when the href escapes the package root or resolves to nothing. Mirrors `resolve_path`.
    /// </summary>
    public static bool TryResolvePath(string baseDir, string href, out CanonicalHref result, out string error)
    {
        result = default;
        error = "";
        var (relativePath, fragment) = SplitHref(href);
        // An href is a URL and an entry name is not: a colon is written `%3A`. Decoded before the path is resolved.
        relativePath = Uri.UnescapeDataString(relativePath).Replace('\\', '/');

        string combined;
        if (relativePath.StartsWith('/'))
            combined = relativePath.TrimStart('/');
        else if (baseDir.Length == 0 || baseDir == ".")
            combined = relativePath;
        else
            combined = $"{baseDir.TrimEnd('/')}/{relativePath}";

        var normalized = new List<string>();
        foreach (var segment in combined.Split('/'))
        {
            switch (segment)
            {
                case "":
                case ".":
                    break;
                case "..":
                    if (normalized.Count == 0)
                    {
                        error = $"EPUB href '{href}' escapes the package root";
                        return false;
                    }
                    normalized.RemoveAt(normalized.Count - 1);
                    break;
                default:
                    normalized.Add(segment);
                    break;
            }
        }

        string path = string.Join("/", normalized);
        if (path.Length == 0)
        {
            error = $"EPUB href '{href}' does not contain a resolvable path";
            return false;
        }

        string? frag = string.IsNullOrEmpty(fragment) ? null : fragment;
        result = new CanonicalHref(path, frag);
        return true;
    }
}
