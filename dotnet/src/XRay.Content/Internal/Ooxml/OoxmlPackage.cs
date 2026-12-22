using XRay.Content.Core;
using XRay.Content.Internal.Archive;
using System.Xml.Linq;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// Thin wrapper over a ZIP-based Office Open XML package. Provides case-sensitive
/// part lookup (matching Rust <c>zip</c>/<c>ZipArchive::by_name</c>) plus helpers to read
/// a part as bytes / UTF-8 string / parsed <see cref="XDocument"/>, a Strict document's namespaces
/// read as the Transitional ones.
/// </summary>
public sealed class OoxmlPackage : IDisposable
{
    private readonly ZipPackage _archive;
    private readonly Dictionary<string, ZipPackage.ZipPart> _entries = new(StringComparer.Ordinal);

    private readonly SecurityLimits _limits;

    public OoxmlPackage(ReadOnlySpan<byte> content) : this(content, null) { }

    /// <summary>
    /// Open a package within <paramref name="limits"/>, or the default ones. A part over them reads as
    /// absent and the document gets a warning naming it, except where a method says that it throws.
    /// </summary>
    public OoxmlPackage(ReadOnlySpan<byte> content, SecurityLimits? limits)
    {
        _limits = limits ?? new SecurityLimits();
        _archive = new ZipPackage(content.ToArray(), limits);
        foreach (var e in _archive.Entries)
            _entries[e.FullName] = e; // later duplicates win, like a dict insert
    }

    public bool Has(string partName) => _entries.ContainsKey(Normalize(partName));

    public byte[]? ReadBytes(string partName) =>
        _entries.TryGetValue(Normalize(partName), out var entry) ? entry.TryReadAll() : null;

    /// <summary><see cref="ReadBytes"/> for the part without which there is no document.</summary>
    /// <exception cref="SecurityException">The part is over a limit.</exception>
    internal byte[]? ReadMainBytes(string partName) =>
        _entries.TryGetValue(Normalize(partName), out var entry) ? entry.ReadAll() : null;

    public string? ReadString(string partName)
    {
        var bytes = ReadBytes(partName);
        if (bytes is null) return null;
        return DecodeXmlText(bytes);
    }

    public XDocument? ReadXml(string partName) => Parse(ReadBytes(partName));

    /// <summary><see cref="ReadXml(string)"/> for the part without which there is no document.</summary>
    /// <exception cref="SecurityException">The part is over a limit.</exception>
    internal XDocument? ReadMainXml(string partName) => Parse(ReadMainBytes(partName));

    private XDocument? Parse(byte[]? bytes)
    {
        if (bytes is null) return null;
        try { return XmlLimits.Parse(StrictNamespaces.ToTransitional(DecodeXmlText(bytes)), LoadOptions.PreserveWhitespace, _limits); }
        catch (Exception e) when (e is not SecurityException && Cancel.NotCancelling) { return null; }
    }

    /// <summary>
    /// Open a part for reading piece by piece, or null when it is absent. For parts that grow with
    /// the document, where <see cref="ReadXml(string)"/> would hold the whole tree at once.
    /// </summary>
    /// <exception cref="SecurityException">
    /// The part is over a limit; a read from the stream throws it too.
    /// </exception>
    public Stream? OpenPart(string partName) =>
        _entries.TryGetValue(Normalize(partName), out var entry) ? entry.Open() : null;

    /// <summary>
    /// An XML reader over a part. Text is decoded as <see cref="ReadXml(string)"/> decodes it: by its byte
    /// order mark, else as UTF-8, whatever the declaration says. A control character XML forbids is
    /// let through, sloppy producers being common and the text around it being good.
    /// </summary>
    public System.Xml.XmlReader? OpenXml(string partName)
    {
        if (OpenPart(partName) is not { } stream) return null;
        return System.Xml.XmlReader.Create(
            new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1 << 16),
            new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Parse,
                XmlResolver = null,
                // The ceiling XDocument.Load applies, which a reader made by hand does not have.
                MaxCharactersFromEntities = 10_000_000,
                CheckCharacters = false,
                CloseInput = true,
            });
    }

    /// <summary>
    /// <see cref="ReadXml(string)"/> for a part nobody promised is small: null, and a warning, when it
    /// is larger than <paramref name="maxBytes"/>, checked while inflating.
    /// </summary>
    public XDocument? ReadXml(string partName, long maxBytes)
    {
        if (!_entries.TryGetValue(Normalize(partName), out var entry)) return null;
        try
        {
            using var s = entry.Open();
            using var ms = new MemoryStream();
            if (!Cancel.CopyBounded(s, ms, maxBytes))
            {
                LimitWarnings.NoteItem("max_part_size", "archive_extraction",
                    $"Comments, charts and drawings in parts larger than {LimitWarnings.Number(maxBytes)} bytes were not read",
                    entry.FullName);
                return null;
            }
            return Parse(ms.ToArray());
        }
        catch (InvalidDataException) { return null; }
        // The part is past what the package may unpack to, which is recorded.
        catch (SecurityException e) when (e.Violation != SecurityViolation.XmlDepthExceeded) { return null; }
    }

    /// <summary>The relationships of a part, by id. Internal targets are resolved to part names.</summary>
    public Dictionary<string, OoxmlRelationship> Relationships(string partName)
    {
        var result = new Dictionary<string, OoxmlRelationship>(StringComparer.Ordinal);
        partName = Normalize(partName);
        int slash = partName.LastIndexOf('/');
        string folder = slash < 0 ? "" : partName[..slash];
        var xml = ReadXml($"{(folder.Length == 0 ? "" : folder + "/")}_rels/{partName[(slash + 1)..]}.rels", 64L << 20);
        if (xml?.Root is null) return result;
        foreach (var r in xml.Root.Elements().Where(e => e.Name.LocalName == "Relationship"))
        {
            if (r.Attribute("Id")?.Value is not { } id || r.Attribute("Target")?.Value is not { } target) continue;
            bool external = r.Attribute("TargetMode")?.Value == "External";
            result[id] = new OoxmlRelationship(
                r.Attribute("Type")?.Value ?? "", external ? target : ResolveTarget(folder, target), external);
        }
        return result;
    }

    private static string ResolveTarget(string folder, string target)
    {
        var parts = target.StartsWith('/') ? new List<string>()
            : folder.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (string piece in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (piece == ".") continue;
            if (piece != "..") parts.Add(piece);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
        }
        return string.Join('/', parts);
    }

    /// <summary>All part names, in archive order.</summary>
    public IEnumerable<string> PartNames => _archive.Entries.Select(e => e.FullName);

    public void Dispose() => _archive.Dispose();

    private static string Normalize(string name) => name.StartsWith('/') ? name[1..] : name;

    /// <summary>Decode part bytes to text, honoring a UTF-8/UTF-16 BOM.</summary>
    internal static string DecodeXmlText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>One relationship: its type URI, and a part name or, when external, an address.</summary>
public sealed record OoxmlRelationship(string Type, string Target, bool External)
{
    /// <summary>Whether this is the kind of relationship whose type URI ends in <paramref name="kind"/>.</summary>
    public bool Is(string kind) => Type.EndsWith("/" + kind, StringComparison.OrdinalIgnoreCase);
}
