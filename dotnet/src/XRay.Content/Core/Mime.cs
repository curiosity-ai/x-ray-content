using System.Text;
using System.Text.Json;

namespace XRay.Content.Core;

/// <summary>
/// MIME detection ported from Rust `core/mime.rs`.
///
/// The extension→MIME table is ported verbatim. Content sniffing reproduces the common
/// signatures directly (the Rust code delegates to the `infer` crate + `mime_guess`; a
/// byte-exact port of those crates is deferred — see PORT_NOTES). The ZIP→Office/iWork/HWPX
/// subsequence scan and the UTF-8 text heuristics are ported faithfully.
/// </summary>
public static class Mime
{
    public const string OctetStream = "application/octet-stream";

    private static readonly Dictionary<string, string> ExtToMime = BuildExtTable();

    /// <summary>Extension-only detection (never reads content). Returns null when unknown.</summary>
    public static string? DetectMimeType(string path, bool checkExists, bool sourceCode = true)
    {
        if (checkExists && !File.Exists(path))
            throw new FileNotFoundException($"File does not exist: {path}", path);

        string ext = Path.GetExtension(path);
        if (ext.StartsWith('.')) ext = ext.Substring(1);
        ext = ext.ToLowerInvariant();
        if (ext.Length > 0 && ExtToMime.TryGetValue(ext, out var mime))
            return mime;

        // Only after the format table has had its say: `.json`, `.yaml`, `.md` and `.html` are
        // languages tree-sitter knows and formats xberg handles, and the format wins.
        if (sourceCode && Internal.Code.CodeLanguages.FromPath(path) is not null)
            return CodeMimeType;

        return null;
    }

    /// <summary>The MIME every source file resolves to, whatever language it turns out to be.</summary>
    public const string CodeMimeType = "text/x-source-code";

    /// <summary>GeoJSON — JSON syntax, routed to the structured extractor.</summary>
    public const string GeoJsonMimeType = "application/geo+json";

    /// <summary>KML — XML syntax, routed to the XML extractor.</summary>
    public const string KmlMimeType = "application/vnd.google-earth.kml+xml";

    /// <summary>KMZ: a ZIP holding a KML document.</summary>
    public const string KmzMimeType = "application/vnd.google-earth.kmz";

    /// <summary>GPX tracks, routes and waypoints.</summary>
    public const string GpxMimeType = "application/gpx+xml";

    /// <summary>Geography Markup Language.</summary>
    public const string GmlMimeType = "application/gml+xml";

    /// <summary>An ESRI shapefile's geometry (<c>.shp</c>).</summary>
    public const string ShpMimeType = "application/vnd.shp";

    /// <summary>A shapefile and its companions in one ZIP.</summary>
    public const string ShapefileZipMimeType = "application/vnd.shp+zip";

    /// <summary>AutoCAD DXF, ASCII or binary.</summary>
    public const string DxfMimeType = "image/vnd.dxf";

    /// <summary>IGES, a CAD exchange format of 80-column records.</summary>
    public const string IgesMimeType = "model/iges";

    /// <summary>A building model in STEP syntax.</summary>
    public const string IfcMimeType = "application/x-ifc";

    /// <summary>A STEP (ISO 10303-21) exchange file.</summary>
    public const string StepMimeType = "model/step";

    /// <summary>A packaged OpenDocument drawing.</summary>
    public const string OdgMimeType = "application/vnd.oasis.opendocument.graphics";

    /// <summary>
    /// The flat single-file XML variant of <see cref="OdgMimeType"/> (<c>.fodg</c>): the whole
    /// package's <c>content.xml</c> inlined as one document, with no ZIP layer.
    /// </summary>
    public const string OdgFlatMimeType = "application/vnd.oasis.opendocument.graphics-flat-xml";

    /// <summary>The ODF namespace bound to the <c>office:</c> prefix, used to confirm that a flat
    /// ODF document's root really is <c>office:document</c> before trusting its
    /// <c>office:mimetype</c>.</summary>
    private const string OdfOfficeNamespace = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    /// <summary>The MS-CFB (compound binary file) signature, shared by legacy .doc/.xls/.ppt.</summary>
    private static bool IsOle2(ReadOnlySpan<byte> b) =>
        b.Length >= 8 && b[0] == 0xD0 && b[1] == 0xCF && b[2] == 0x11 && b[3] == 0xE0 &&
        b[4] == 0xA1 && b[5] == 0xB1 && b[6] == 0x1A && b[7] == 0xE1;

    /// <summary>
    /// Identify a legacy MS-CFB compound document (.doc/.xls/.ppt) from its root storage CLSID,
    /// returning null when the container declares one this port does not recognise.
    /// </summary>
    /// <remarks>
    /// Ports upstream's <c>detect_ole2_package</c>. The container magic is shared by every legacy
    /// Office binary format, so without this a <c>.xls</c> or <c>.ppt</c> whose extension is
    /// missing or wrong was answered as <c>application/msword</c>. A compound file cannot be
    /// typed from a truncated prefix — locating the root directory entry means following the FAT
    /// sector chain, and a chain built from a partial read references sectors the buffer does not
    /// contain — so this is only attempted against the whole file (xberg-io/xberg#1590).
    /// </remarks>
    private static string? DetectOle2Package(ReadOnlySpan<byte> content)
    {
        if (!IsOle2(content)) return null;
        try
        {
            var file = Internal.Cfb.CompoundFile.Open(content);
            return file.RootClsid.ToString() switch
            {
                "00020810-0000-0000-c000-000000000046" or "00020820-0000-0000-c000-000000000046"
                    => "application/vnd.ms-excel",
                "00020906-0000-0000-c000-000000000046" => "application/msword",
                "64818d10-4f9b-11cf-86ea-00aa00b929e8" => "application/vnd.ms-powerpoint",
                // An X-Ray addition: a Project plan is told by the names of its streams, whatever wrote it.
                _ => Internal.Project.MppReader.Version(file) is not null ? ProjectMimeType : null,
            };
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Content-based detection. Returns null when the type cannot be determined.</summary>
    public static string? DetectMimeTypeFromBytes(ReadOnlySpan<byte> content, bool sourceCode = true)
    {
        // Before the signatures: the free text of an IGES file's first record may start with one, such as "BM".
        if (MimeSniffers.LooksLikeIges(content)) return IgesMimeType;

        string? magic = SniffMagic(content);
        if (magic is not null)
        {
            if (IsOle2(content) && DetectOle2Package(content) is { } ole2) return ole2;
            if (magic == "application/zip")
            {
                string? office = DetectZipPackage(content);
                if (office is not null) return office;
            }
            if (SupportedMimeTypes.Contains(magic) || magic.StartsWith("image/"))
            {
                // The magic sniff reads the `<?xml` declaration and stops at generic XML, so the
                // vocabulary check has to run before that result is returned. A caller may pass a
                // truncated header, so decode lossily: a split multi-byte character must not
                // suppress the check.
                if (IsGenericXmlMime(magic))
                {
                    string prolog = System.Text.Encoding.UTF8.GetString(
                        content[..Math.Min(content.Length, 8192)]);
                    string? vocabulary = XmlVocabulary(prolog.TrimStart());
                    if (vocabulary is not null) return vocabulary;
                }
                return magic;
            }
            // else fall through to PST/text heuristics
        }

        // PST
        if (content.Length >= 4 && content[0] == 0x21 && content[1] == 0x42 && content[2] == 0x44 && content[3] == 0x4E)
            return "application/vnd.ms-outlook-pst";
        if (MimeSniffers.IsShapefile(content)) return ShpMimeType;
        if (MimeSniffers.IsDxf(content)) return DxfMimeType;
        if (MimeSniffers.StepFamily(content) is { } step) return step;

        // Saved web pages, an X-Ray addition.
        if (Internal.Web.WebArchiveReader.IsSafari(content)) return Extractors.WebArchiveExtractor.SafariMimeType;
        if (Internal.Web.WebArchiveReader.IsMhtml(content)) return Extractors.WebArchiveExtractor.MhtmlMimeType;

        // UTF-8 text heuristics
        string? text = TryDecodeUtf8(content);
        if (text is not null)
        {
            string trimmed = text.TrimStart();
            if ((trimmed.StartsWith('{') || trimmed.StartsWith('[')) && JsonMimeOf(text) is { } json)
                return json;
            // The HTML test must precede the generic `<` fallback. Behind it, the fallback claims
            // every tag first and the HTML test never runs — upstream's issue #235, which this
            // port had inherited. It went unnoticed while the extension always won; once content
            // can overrule the extension, every HTML file routes to the XML extractor.
            // The WHATWG sniffing table, which upstream reaches through `infer`. It sits inside
            // the UTF-8 branch, as upstream's own HTML test does: a file that does not decode is
            // not a document whose opening bytes can be read as markup, whatever they spell. A
            // corrupted download with an ISP error page stapled in front of a real PDF is exactly
            // that, and hoisting this ahead of the decode handed those files to the HTML
            // extractor, which emitted the PDF's raw bytes as a paragraph.
            if (SniffWhatwgHtml(content)) return "text/html";
            if (!trimmed.StartsWith("<?xml", StringComparison.Ordinal) && LooksLikeHtml(SkipLeadingComments(trimmed)))
                return "text/html";
            if (trimmed.StartsWith("<?xml", StringComparison.Ordinal) || trimmed.StartsWith('<'))
                return XmlVocabulary(trimmed) ?? "application/xml";
            if (trimmed.StartsWith("%PDF", StringComparison.Ordinal))
                return "application/pdf";
            // A shebang is the last thing checked: every signature above is more specific than
            // "some script", and a file that matched one of them is not source whatever its
            // first line says.
            if (sourceCode && Internal.Code.CodeLanguages.FromContent(trimmed) is not null)
                return CodeMimeType;
            return "text/plain";
        }

        // Not UTF-8, but a legacy single-byte encoding is text the extractors read.
        return MimeSniffers.LooksLikeLegacyText(content) ? "text/plain" : null;
    }

    /// <summary>
    /// Resolve the type of a file whose extension is already known, letting content overrule the
    /// extension when the two disagree.
    /// <para>
    /// An extension is a claim, not evidence, and the corpus is full of files where it is simply
    /// wrong — DocTags streams named <c>.doctags.txt</c>, markup saved as <c>.txt</c>. Where the
    /// content carries a recognisable signature, it decides.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Three cases keep the extension despite disagreement, because the content signature is
    /// strictly less informative than the extension rather than in conflict with it: plain text
    /// says nothing at all; generic XML cannot tell FictionBook from DocBook; generic JSON cannot
    /// tell a notebook from line-delimited JSON.
    /// </remarks>
    public static string ResolveWithContent(string? extensionMime, ReadOnlySpan<byte> content, bool sourceCode = true) =>
        ResolveWithContent(extensionMime, content, sourceCode, null);

    /// <summary><see cref="ResolveWithContent(string?, ReadOnlySpan{byte}, bool)"/> for a file whose name is known:
    /// a <c>.dot</c> that is text is a Graphviz graph rather than a Word template.</summary>
    internal static string ResolveWithContent(string? extensionMime, ReadOnlySpan<byte> content, bool sourceCode, string? path)
    {
        if (extensionMime is null)
            return DetectMimeTypeFromBytes(content, sourceCode) ?? OctetStream;

        // Upstream reads a 4 KiB header rather than the whole file, which is visible behaviour:
        // the JSON check parses what it was given, so a large JSON body in a mis-named file does
        // not validate and does not override.
        var header = content.Length > MagicHeaderBytes ? content[..MagicHeaderBytes] : content;
        if (header.IsEmpty) return extensionMime;

        // A compound file is the exception to reading only the header: its magic names the
        // container, not the format, and the root directory entry that does name the format is
        // reached by following the FAT sector chain — through sectors a 4 KiB prefix does not
        // contain (xberg-io/xberg#1590). Resolve it over the whole buffer instead.
        string? fromMagic = IsOle2(content) ? DetectOle2Package(content)
            : IsZip(content) ? DetectMimeTypeFromBytes(content, sourceCode)
            : header.Length < content.Length && MimeSniffers.LooksLikeIgesHead(header) ? IgesMimeType
            : DetectMimeTypeFromBytes(header, sourceCode);
        if (fromMagic is null or "text/plain" or OctetStream && MayBeJson(content)) fromMagic = "application/json";
        if (sourceCode && fromMagic == "text/plain" && path is not null
            && Path.GetExtension(path).Equals(".dot", StringComparison.OrdinalIgnoreCase)) return CodeMimeType;
        if (fromMagic is null || fromMagic == extensionMime) return extensionMime;

        if (fromMagic == "text/plain") return extensionMime;
        // A saved page is written as a message, and one named as a message is read as it.
        if (extensionMime == "message/rfc822" && fromMagic == Extractors.WebArchiveExtractor.MhtmlMimeType) return extensionMime;
        // A more specific vocabulary only outranks the generic syntax it is written in when this
        // port can actually extract it: `.atom` and `.gltf` are XML and JSON vocabularies nothing
        // here handles, so a file with one of those extensions is better served as the XML or
        // JSON the content says it is than as a type no extractor claims (upstream
        // `fix(mime): reject unsupported vocabulary MIME`).
        if (IsGenericXmlMime(fromMagic) && IsSpecificXmlMime(extensionMime)
            && SupportedMimeTypes.Contains(extensionMime)) return extensionMime;
        if (fromMagic == "application/json" && IsSpecificJsonMime(extensionMime)
            && SupportedMimeTypes.Contains(extensionMime)) return extensionMime;
        if (IsAmbiguousContainer(fromMagic)) return extensionMime;
        if (IsCompatibleOoxml(extensionMime, fromMagic)) return extensionMime;

        return SupportedMimeTypes.Contains(fromMagic) || fromMagic.StartsWith("image/", StringComparison.Ordinal)
            ? fromMagic
            : extensionMime;
    }

    /// <summary>Whether the generic package type found in the content is the family of the extension's.</summary>
    private static bool IsCompatibleOoxml(string extensionMime, string contentMime) => contentMime switch
    {
        Docx => extensionMime is "application/vnd.ms-word.document.macroEnabled.12"
            or "application/vnd.openxmlformats-officedocument.wordprocessingml.template"
            or "application/vnd.ms-word.template.macroEnabled.12",
        Pptx => extensionMime is "application/vnd.ms-powerpoint.presentation.macroEnabled.12"
            or "application/vnd.openxmlformats-officedocument.presentationml.slideshow"
            or "application/vnd.openxmlformats-officedocument.presentationml.template"
            or "application/vnd.ms-powerpoint.template.macroEnabled.12",
        Xlsx => extensionMime is "application/vnd.ms-excel.sheet.macroEnabled.12"
            or "application/vnd.ms-excel.addin.macroEnabled.12"
            or "application/vnd.ms-excel.template.macroEnabled.12"
            or "application/vnd.ms-excel.sheet.binary.macroEnabled.12"
            or "application/vnd.openxmlformats-officedocument.spreadsheetml.template",
        _ => false,
    };

    /// <summary>
    /// Whether the start of a file is JSON, or a prefix of it. The header alone is usually cut inside a
    /// value, so twice as much is read and running out of it is not held against the file.
    /// Port of <c>bounded_content_may_be_json</c>.
    /// </summary>
    private static bool MayBeJson(ReadOnlySpan<byte> content)
    {
        var probe = content.Length > 2 * MagicHeaderBytes ? content[..(2 * MagicHeaderBytes)] : content;
        var start = probe.TrimStart(" \t\r\n"u8);
        if (start.IsEmpty || start[0] is not ((byte)'{' or (byte)'[')) return false;
        try
        {
            var reader = new Utf8JsonReader(start, isFinalBlock: probe.Length == content.Length,
                new JsonReaderState(new JsonReaderOptions { MaxDepth = 128 }));
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// The type a caller's MIME string names: its essence, in the registry's spelling where it is a known
    /// one, with the aliases that stand for another type resolved. Port of <c>validate_mime_type</c>; a type
    /// nothing extracts is returned as it came.
    /// </summary>
    internal static string Normalize(string mimeType)
    {
        int parameters = mimeType.IndexOf(';');
        string essence = (parameters < 0 ? mimeType : mimeType[..parameters]).Trim();
        if (!SupportedMimeTypes.TryGetValue(essence, out string? known)) return mimeType;
        return known switch
        {
            "application/x-tex" => "application/x-latex",
            "application/x-sh" or "text/x-sh" or "text/x-shellscript" or "text/x-python" or "text/x-r-source"
                or "text/x-julia" or "text/vnd.graphviz" or "text/x-plantuml" => CodeMimeType,
            "application/vnd.docling.doctags" => "text/vnd.docling.doctags",
            "application/vnd.apple.pages" => "application/x-iwork-pages-sffpages",
            "application/vnd.apple.numbers" => "application/x-iwork-numbers-sffnumbers",
            "application/vnd.apple.keynote" => "application/x-iwork-keynote-sffkey",
            "application/x-project" or "application/x-msproject" or "application/msproject" or "application/mpp" => ProjectMimeType,
            "multipart/related" or "application/x-mht" or "application/x-mhtml" or "application/mhtml" or "message/x-mhtml" or "text/x-mhtml"
                => Extractors.WebArchiveExtractor.MhtmlMimeType,
            _ => known,
        };
    }

    /// <summary>Whether the type says nothing about the content, so detection should run.</summary>
    internal static bool IsGeneric(string mimeType) =>
        mimeType.Split(';')[0].Trim().Equals(OctetStream, StringComparison.OrdinalIgnoreCase);

    /// <summary>How much of a file upstream reads when checking content against the extension.</summary>
    private const int MagicHeaderBytes = 4096;

    /// <summary>Microsoft Project in all its forms: .mpp, .mpt, .mpx and Project XML.</summary>
    internal const string ProjectMimeType = "application/vnd.ms-project";

    private const string DocbookMimeType = "application/docbook+xml";
    private const string JatsMimeType = "application/x-jats+xml";

    /// <summary>
    /// The XML vocabulary <paramref name="trimmed"/> declares, if it declares one.
    /// </summary>
    /// <remarks>
    /// Real DocBook and JATS documents use the <c>.xml</c> extension, so the extension map alone
    /// routes them to the generic XML extractor and their structure and equations are lost. The
    /// test is structural rather than a search of the text: a public identifier counts only
    /// inside the DOCTYPE declaration, and a namespace only when the root element declares it, so
    /// a stylesheet, schema or catalog that merely names DocBook keeps its generic routing.
    /// </remarks>
    private static string? XmlVocabulary(string trimmed)
    {
        string? doctype = DeclarationOf(trimmed, "<!DOCTYPE");
        if (doctype is not null)
        {
            if (doctype.Contains("//OASIS//DTD DocBook", StringComparison.Ordinal)) return DocbookMimeType;
            if (doctype.Contains("//NLM//DTD JATS", StringComparison.Ordinal)
                || doctype.Contains("//NLM//DTD Journal", StringComparison.Ordinal)) return JatsMimeType;
        }
        string? root = RootStartTag(trimmed);
        if (root is null) return null;
        // An X-Ray addition: Microsoft Project's XML format is a plan like an .mpp.
        if (RootLocalNameIs(root, "Project") && Internal.Project.MspdiReader.IsNamespace(RootNamespace(root) ?? "")) return ProjectMimeType;
        if (RootIsInNamespace(root, "http://docbook.org/ns/docbook")) return DocbookMimeType;
        if (RootLocalNameIs(root, "kml") && RootIsInNamespace(root, "http://www.opengis.net/kml/2.2")) return KmlMimeType;
        if (RootLocalNameIs(root, "gpx") && (RootIsInNamespace(root, "http://www.topografix.com/GPX/1/1")
                                             || RootIsInNamespace(root, "http://www.topografix.com/GPX/1/0"))) return GpxMimeType;
        // A WFS response or an application schema binds the prefix on a FeatureCollection of its own.
        foreach (string gml in (string[])["http://www.opengis.net/gml", "http://www.opengis.net/gml/3.2"])
            if (RootIsInNamespace(root, gml)
                || RootLocalNameIs(root, "FeatureCollection") && RootAttributeValue(root, "xmlns:gml") == gml) return GmlMimeType;
        // A flat ODF document carries the packaged MIME type inside itself, as the root
        // element's `office:mimetype`, rather than as a separate file in a ZIP — so content
        // detection reads that attribute rather than sniffing a container.
        if (RootIsInNamespace(root, OdfOfficeNamespace)
            && RootLocalNameIs(root, "document")
            && RootAttributeValue(root, "office:mimetype") == OdgMimeType)
            return OdgFlatMimeType;
        return RootLocalNameIs(root, "html") && RootIsInNamespace(root, "http://www.w3.org/1999/xhtml")
            ? "application/xhtml+xml"
            : null;
    }

    /// <summary>The local name of the root element, ignoring any namespace prefix.</summary>
    private static bool RootLocalNameIs(string root, string localName)
    {
        string name = root.TrimStart('<').Split(' ', '\t', '\n', '\r', '>', '/')[0];
        int colon = name.IndexOf(':');
        return (colon >= 0 ? name[(colon + 1)..] : name) == localName;
    }

    /// <summary>The value of a quoted attribute on the root start tag, or null when absent.</summary>
    private static string? RootAttributeValue(string root, string attribute)
    {
        int i = 0;
        while (i < root.Length && !char.IsWhiteSpace(root[i])) i++;
        while (true)
        {
            while (i < root.Length && char.IsWhiteSpace(root[i])) i++;
            if (i >= root.Length || root[i] is '>' or '/') return null;
            int start = i;
            while (i < root.Length && !char.IsWhiteSpace(root[i]) && root[i] is not ('=' or '>' or '/')) i++;
            var name = root.AsSpan(start, i - start);
            while (i < root.Length && char.IsWhiteSpace(root[i])) i++;
            if (i >= root.Length || root[i] != '=') return null;
            i++;
            while (i < root.Length && char.IsWhiteSpace(root[i])) i++;
            if (i >= root.Length || root[i] is not ('"' or '\'')) return null;
            int end = root.IndexOf(root[i], i + 1);
            if (end < 0) return null;
            if (name.SequenceEqual(attribute)) return root[(i + 1)..end];
            i = end + 1;
        }
    }

    /// <summary>
    /// Whether the root element itself belongs to <paramref name="ns"/>. A declaration alone
    /// proves nothing — an XSL stylesheet that transforms DocBook binds the namespace on its own
    /// root — so the element belongs to it only when the binding it carries is the one its name
    /// uses.
    /// </summary>
    private static bool RootIsInNamespace(string root, string ns) => RootNamespace(root) == ns;

    private static string? RootNamespace(string root)
    {
        string name = root.TrimStart('<').Split(' ', '\t', '\n', '\r', '>', '/')[0];
        int colon = name.IndexOf(':');
        return RootAttributeValue(root, colon >= 0 ? $"xmlns:{name[..colon]}" : "xmlns");
    }

    /// <summary>
    /// The declaration beginning with <paramref name="opener"/>, delimiters included. An internal
    /// subset may hold a <c>&gt;</c> inside its brackets, so the scan tracks bracket depth rather
    /// than searching for a <c>]</c> anywhere in the document — a <c>]</c> in the body would
    /// otherwise stretch the declaration over the whole file.
    /// </summary>
    private static string? DeclarationOf(string trimmed, string opener)
    {
        int start = trimmed.IndexOf(opener, StringComparison.Ordinal);
        if (start < 0) return null;
        string rest = trimmed[start..];
        int end = DoctypeEnd(rest[opener.Length..]);
        return end < 0 ? null : rest[..(opener.Length + end)];
    }

    /// <summary>
    /// The offset of the <c>&gt;</c> that closes a <c>&lt;!DOCTYPE</c> declaration whose tail
    /// starts at <paramref name="tail"/>, or -1 when it never closes.
    /// </summary>
    private static int DoctypeEnd(string tail)
    {
        int bracketDepth = 0;
        for (int i = 0; i < tail.Length; i++)
        {
            char c = tail[i];
            if (c == '[') bracketDepth++;
            else if (c == ']') { if (bracketDepth > 0) bracketDepth--; }
            else if (c == '>' && bracketDepth == 0) return i;
        }
        return -1;
    }

    /// <summary>The document's root start tag, skipping declarations and processing instructions.</summary>
    private static string? RootStartTag(string trimmed)
    {
        string rest = trimmed;
        while (true)
        {
            int open = rest.IndexOf('<');
            if (open < 0) return null;
            rest = rest[open..];
            if (rest.StartsWith("<?", StringComparison.Ordinal) || rest.StartsWith("<!", StringComparison.Ordinal))
            {
                int skip;
                if (rest.StartsWith("<!DOCTYPE", StringComparison.Ordinal))
                {
                    string? decl = DeclarationOf(rest, "<!DOCTYPE");
                    if (decl is null) return null;
                    skip = decl.Length;
                }
                else
                {
                    skip = rest.IndexOf('>');
                    if (skip < 0) return null;
                }
                if (skip + 1 > rest.Length) return null;
                rest = rest[(skip + 1)..];
                continue;
            }
            int close = rest.IndexOf('>');
            return close < 0 ? null : rest[..(close + 1)];
        }
    }

    private static bool IsGenericXmlMime(string mime) => mime is "application/xml" or "text/xml";

    private static bool IsSpecificXmlMime(string mime) =>
        mime != "application/xml"
        && (mime.EndsWith("+xml", StringComparison.Ordinal) || mime.Contains("xml+", StringComparison.Ordinal));

    /// <summary>
    /// Signatures that identify a container without identifying the format inside it, and so can
    /// never overrule an extension that names one.
    /// <para>
    /// An OLE compound file is the container for .doc, .xls, .ppt, .msg and .hwp alike; telling
    /// them apart needs the root storage's CLSID, which this port does not read, so the sniffer
    /// answers <c>application/msword</c> as a placeholder rather than a finding. A ZIP that is
    /// not recognised as one of the Office or ODF layouts is likewise just a ZIP — an .epub is
    /// one, and so is a .jar.
    /// </para>
    /// </summary>
    public static bool IsAmbiguousContainer(string mime) =>
        mime is "application/msword" or "application/zip";

    private static bool IsSpecificJsonMime(string mime) =>
        mime != "application/json"
        && (mime.EndsWith("+json", StringComparison.Ordinal)
            || mime is "application/x-ndjson" or "application/jsonl" or "application/x-jsonlines");

    /// <summary>
    /// Elements common enough at the start of a bare HTML fragment to identify one. A whole
    /// document announces itself with a doctype or an <c>&lt;html&gt;</c> tag; a fragment has
    /// only its first element to go on.
    /// </summary>
    private static readonly HashSet<string> HtmlFragmentElements = new(StringComparer.Ordinal)
    {
        "a", "b", "blockquote", "body", "br", "button", "div", "em", "figcaption", "figure",
        "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hr", "i",
        "iframe", "img", "input", "label", "li", "main", "meta", "nav", "ol", "option", "p",
        "pre", "script", "select", "span", "strong", "style", "table", "tbody", "td", "textarea",
        "tfoot", "th", "thead", "tr", "ul",
    };

    /// <summary>
    /// Skip any leading comments, so the markup test sees the document's first real tag.
    /// </summary>
    /// <remarks>
    /// The WHATWG sniffing table upstream reaches through <c>infer</c> lists <c>&lt;!--</c> among
    /// the HTML openings outright — a document that starts with a comment is HTML. Applying that
    /// only after the content is known to be text keeps a binary file with an HTML preamble (a
    /// captive-portal page prepended to a PDF, which the corpus has) routed by its real
    /// signature, while a page whose first line is a <c>Last-Modified</c> note above the DOCTYPE
    /// is recognised rather than handed to the XML extractor as a tag outline.
    /// </remarks>
    private static string SkipLeadingComments(string trimmed)
    {
        while (trimmed.StartsWith("<!--", StringComparison.Ordinal))
        {
            int end = trimmed.IndexOf("-->", 4, StringComparison.Ordinal);
            if (end < 0) return trimmed;
            trimmed = trimmed[(end + 3)..].TrimStart();
        }
        return trimmed;
    }

    /// <summary>Whether markup opens as HTML rather than as some other XML vocabulary.</summary>
    private static bool LooksLikeHtml(string trimmed)
    {
        string lowered = (trimmed.Length > 16 ? trimmed[..16] : trimmed).ToLowerInvariant();
        if (lowered.StartsWith("<!doctype html", StringComparison.Ordinal)
            || lowered.StartsWith("<html", StringComparison.Ordinal))
            return true;

        if (!trimmed.StartsWith('<')) return false;
        string afterBracket = trimmed[1..];

        int nameLength = 0;
        while (nameLength < afterBracket.Length && char.IsAsciiLetterOrDigit(afterBracket[nameLength]))
            nameLength++;

        // The tag has to actually end here, so `<tr:foo>` — a namespace prefix that happens to
        // collide with an HTML element name — stays XML.
        if (nameLength >= afterBracket.Length) return false;
        if (afterBracket[nameLength] is not ('>' or ' ' or '/' or '\t' or '\n' or '\r')) return false;

        return HtmlFragmentElements.Contains(afterBracket[..nameLength].ToLowerInvariant());
    }

    /// <summary>
    /// The WHATWG mime-sniffing table's HTML openings, as <c>infer</c>'s <c>is_html</c>
    /// implements them: one of these tag names, case-insensitive, after leading whitespace, and
    /// terminated by a space or <c>&gt;</c> so that <c>&lt;HTML</c> on its own does not count.
    /// </summary>
    private static bool SniffWhatwgHtml(ReadOnlySpan<byte> content)
    {
        int i = 0;
        while (i < content.Length && content[i] is 0x09 or 0x0A or 0x0C or 0x0D or 0x20) i++;
        var buf = content[i..];
        foreach (string value in WhatwgHtmlOpenings)
        {
            if (buf.Length <= value.Length) continue;
            bool same = true;
            for (int k = 0; k < value.Length && same; k++)
            {
                char c = (char)buf[k];
                if (c is >= 'a' and <= 'z') c = (char)(c - 32);
                same = c == value[k];
            }
            if (same && (buf[value.Length] == 0x20 || buf[value.Length] == 0x3E)) return true;
        }
        return false;
    }

    private static readonly string[] WhatwgHtmlOpenings =
    {
        "<!DOCTYPE HTML", "<HTML", "<HEAD", "<SCRIPT", "<IFRAME", "<H1", "<DIV", "<FONT",
        "<TABLE", "<A", "<STYLE", "<TITLE", "<B", "<BODY", "<BR", "<P", "<!--",
    };

    private static string? SniffMagic(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
        if (b.Length >= 3 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46) return "image/gif";
        if (b.Length >= 12 && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return "image/webp";
        if (b.Length >= 2 && b[0] == 0x42 && b[1] == 0x4D) return "image/bmp";
        if (b.Length >= 4 && ((b[0] == 0x49 && b[1] == 0x49 && b[2] == 0x2A && b[3] == 0x00) ||
                              (b[0] == 0x4D && b[1] == 0x4D && b[2] == 0x00 && b[3] == 0x2A))) return "image/tiff";
        if (b.Length >= 4 && b[0] == 0x25 && b[1] == 0x50 && b[2] == 0x44 && b[3] == 0x46) return "application/pdf";
        // Photoshop `8BPS`, PSD and PSB alike, as `infer` reports it. Upstream sniffs it too but has
        // no extractor for it; here it routes to PsdExtractor, an X-Ray addition.
        if (b.Length >= 4 && b[0] == 0x38 && b[1] == 0x42 && b[2] == 0x50 && b[3] == 0x53)
            return "image/vnd.adobe.photoshop";
        // CGM, binary or clear text, routed to CgmExtractor, an X-Ray addition; neither has a fixed magic number.
        if (XRay.Cgm.CgmDocument.IsCgm(b)) return "image/cgm";
        if (b.StartsWith("{\\rtf"u8)) return "application/rtf";
        // Microsoft Project's exchange format, an X-Ray addition.
        if (Internal.Project.MpxReader.IsMpx(b)) return ProjectMimeType;
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x4F, 0xFF, 0x51])) return "image/j2c";
        if (b.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A])) return "image/jp2";
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x57, 0x50, 0x43])) return "application/vnd.wordperfect";
        if (b.Length > 262 && b.Slice(257, 5).SequenceEqual("ustar"u8)) return "application/x-tar";
        if (b.StartsWith("#!"u8)) return CodeMimeType;
        // OLE2 / CFB compound file (doc/xls/ppt/msg/hwp). The container magic names only the
        // container, so `DetectMimeTypeFromBytes` follows up with the root storage's CLSID;
        // `application/msword` is what a caller sees when that read cannot settle it.
        if (IsOle2(b)) return "application/msword";
        if (b.Length >= 6 && b[0] == 0x37 && b[1] == 0x7A && b[2] == 0xBC && b[3] == 0xAF && b[4] == 0x27 && b[5] == 0x1C)
            return "application/x-7z-compressed";
        if (b.Length >= 2 && b[0] == 0x1F && b[1] == 0x8B) return "application/gzip";
        // ZIP (PK\x03\x04) — catch-all; caller runs office subsequence scan.
        return IsZip(b) ? "application/zip" : null;
    }

    private static bool IsZip(ReadOnlySpan<byte> b) =>
        b.Length >= 4 && b[0] == 0x50 && b[1] == 0x4B && b[2] is 0x03 or 0x05 or 0x07;

    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string Pptx = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>
    /// The format of a ZIP-based package: what its <c>mimetype</c> entry declares, else what its content types
    /// declare for the main part, else what the names in its directory show. Port of <c>detect_zip_package</c>.
    /// Null for a plain archive.
    /// </summary>
    private static string? DetectZipPackage(ReadOnlySpan<byte> content)
    {
        try
        {
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(content.ToArray()));
            if (archive.Entries.Count > new SecurityLimits().MaxFilesInArchive) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            System.IO.Compression.ZipArchiveEntry? mimetype = null, contentTypes = null;
            bool twoTypes = false, twoContentTypes = false;
            foreach (var entry in archive.Entries)
            {
                names.Add(entry.FullName);
                if (entry.FullName == "mimetype") { twoTypes |= mimetype is not null; mimetype = entry; }
                else if (entry.FullName == "[Content_Types].xml") { twoContentTypes |= contentTypes is not null; contentTypes = entry; }
            }
            if (mimetype is { Length: <= 64 } && !twoTypes)
            {
                using var reader = new StreamReader(mimetype.Open());
                var buffer = new char[65];
                string declared = new string(buffer, 0, reader.ReadBlock(buffer)).Trim();
                if (declared is "application/vnd.oasis.opendocument.text" or "application/vnd.oasis.opendocument.presentation"
                    or "application/vnd.oasis.opendocument.spreadsheet" or "application/epub+zip") return declared;
                if (declared == "application/hwp+zip" && names.Contains("Contents/content.hpf")) return "application/haansofthwpx";
            }
            if (contentTypes is { Length: <= 64 * 1024 } && !twoContentTypes && OoxmlPackage(contentTypes) is { } ooxml) return ooxml;
            return PackageByNames(names);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or System.Xml.XmlException or IOException)
        {
            return null;
        }
    }

    private static string? OoxmlPackage(System.IO.Compression.ZipArchiveEntry contentTypes)
    {
        using var reader = new StreamReader(contentTypes.Open());
        var buffer = new char[64 * 1024];
        string? found = null;
        foreach (var part in Cancel.ParseXml(new string(buffer, 0, reader.ReadBlock(buffer))).Descendants())
        {
            if (part.Name.LocalName != "Override") continue;
            string family = (string?)part.Attribute("PartName") switch
            {
                "/word/document.xml" => "word",
                "/ppt/presentation.xml" => "ppt",
                "/xl/workbook.xml" or "/xl/workbook.bin" => "xl",
                _ => "",
            };
            string type = (string?)part.Attribute("ContentType") ?? "";
            string? mime = (family, type.Replace(".main+xml", "").Replace(".binary.macroEnabled.main", ".binary.macroEnabled")) switch
            {
                ("word", Docx) => Docx,
                ("word", "application/vnd.openxmlformats-officedocument.wordprocessingml.template" and var t) => t,
                ("word", "application/vnd.ms-word.document.macroEnabled" and var t) => t + ".12",
                ("word", "application/vnd.ms-word.template.macroEnabledTemplate") => "application/vnd.ms-word.template.macroEnabled.12",
                ("ppt", Pptx) => Pptx,
                ("ppt", "application/vnd.openxmlformats-officedocument.presentationml.slideshow"
                    or "application/vnd.openxmlformats-officedocument.presentationml.template") => type.Replace(".main+xml", ""),
                ("ppt", "application/vnd.ms-powerpoint.presentation.macroEnabled" or "application/vnd.ms-powerpoint.template.macroEnabled")
                    => type.Replace(".main+xml", ".12"),
                ("xl", Xlsx) => Xlsx,
                ("xl", "application/vnd.openxmlformats-officedocument.spreadsheetml.template" and var t) => t,
                ("xl", "application/vnd.ms-excel.sheet.macroEnabled" or "application/vnd.ms-excel.template.macroEnabled"
                    or "application/vnd.ms-excel.addin.macroEnabled") => type.Replace(".main+xml", ".12"),
                ("xl", "application/vnd.ms-excel.sheet.binary.macroEnabled" and var t) => t + ".12",
                _ => null,
            };
            if (mime is null) continue;
            if (found is not null) return null;
            found = mime;
        }
        return found;
    }

    private static string? PackageByNames(HashSet<string> names)
    {
        if (names.Contains("Contents/content.hpf")) return "application/haansofthwpx";
        if (names.Contains("word/document.xml")) return Docx;
        if (names.Contains("xl/workbook.xml")) return Xlsx;
        if (names.Contains("ppt/presentation.xml")) return Pptx;
        // A Numbers package carries `Index/Document.iwa` as well, so the parts that tell it apart come first.
        if (names.Contains("Index/CalculationEngine.iwa")) return "application/x-iwork-numbers-sffnumbers";
        if (names.Contains("Index/Presentation.iwa")
            || names.Any(n => n.StartsWith("Index/Slide-", StringComparison.Ordinal) || n.StartsWith("Index/Slide_", StringComparison.Ordinal)))
            return "application/x-iwork-keynote-sffkey";
        if (names.Contains("Index/Document.iwa")) return "application/x-iwork-pages-sffpages";

        var root = names.Where(n => !n.Contains('/') && !n.Contains('\\')).ToList();
        // A KMZ's document is at the root; beside other root files a `.kml` is one member of an ordinary archive.
        if (root.Count > 0 && root.All(n => n.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))) return KmzMimeType;
        var tables = root.Where(n => n.EndsWith(".dbf", StringComparison.OrdinalIgnoreCase))
            .Select(n => n[..^4]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return root.Any(n => n.EndsWith(".shp", StringComparison.OrdinalIgnoreCase) && tables.Contains(n[..^4]))
            ? ShapefileZipMimeType
            : null;
    }

    private static string? TryDecodeUtf8(ReadOnlySpan<byte> content)
    {
        try
        {
            var enc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return enc.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>The JSON type of a text, or null when it is not JSON. Port of <c>is_geojson</c> for the split.</summary>
    private static string? JsonMimeOf(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 128 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String) return "application/json";
            bool Array(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array;
            bool geo = type.GetString() switch
            {
                "Feature" => root.TryGetProperty("geometry", out _) && root.TryGetProperty("properties", out _),
                "FeatureCollection" => Array("features"),
                "GeometryCollection" => Array("geometries"),
                "Point" or "MultiPoint" or "LineString" or "MultiLineString" or "Polygon" or "MultiPolygon" => Array("coordinates"),
                _ => false,
            };
            return geo ? GeoJsonMimeType : "application/json";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    public static IReadOnlyList<string> GetExtensionsForMime(string mimeType) =>
        ExtToMime.Where(kv => kv.Value == mimeType).Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();

    public static IReadOnlyList<(string Extension, string MimeType)> ListSupportedFormats() =>
        ExtToMime.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Key, StringComparer.Ordinal).ToList();

    private static readonly HashSet<string> SupportedMimeTypes = new(ExtToMime.Values, StringComparer.OrdinalIgnoreCase)
    {
        "text/troff", "text/x-mdoc", "text/x-pod", "text/x-dokuwiki", "text/x-gfm",
        "text/x-markdown-extra", "text/x-multimarkdown", "text/x-pandoc", "application/csl+json", CodeMimeType,
        // Aliases of the types in the extension table.
        "text/x-asciidoc", "text/x-markdown", "application/x-quarto", "text/x-mdx", "text/djot", "application/vnd.docling.doctags",
        "application/docx", "application/vnd.ms-excel.addin.macroEnabled", "application/x-dbf", "application/dbase",
        "application/hwp+zip", "application/wordperfect", "image/x-bmp", "image/x-ms-bmp", "image/pjpeg", "image/jpg", "image/x-tiff",
        "text/json", "application/vnd.geo+json", "application/jsonl", "application/x-jsonlines",
        "application/x-yaml", "text/yaml", "text/x-yaml", "text/toml", "text/xml", "application/x-zip-compressed",
        "application/tar", "application/x-gtar", "application/x-ustar", "application/x-gzip", "text/x-rst",
        "text/x-org", "application/x-org", "application/x-epub+zip", "application/vnd.epub+zip", "text/rtf",
        "text/x-bibtex", "application/x-biblatex", "application/x-fictionbook", "text/x-fictionbook",
        "application/x-opml+xml", "text/x-opml", "text/docbook", "text/jats", "text/x-tex", "application/x-tex",
        "text/x-typst", "application/x-typst",
        "application/vnd.apple.pages", "application/vnd.apple.numbers", "application/vnd.apple.keynote",
        "application/x-sh", "text/x-sh", "text/x-shellscript", "text/x-python", "text/x-r-source", "text/x-julia",
        "text/vnd.graphviz", "text/x-plantuml",
        "application/x-project", "application/x-msproject", "application/msproject", "application/mpp",
        "multipart/related", "application/x-mht", "application/x-mhtml", "application/mhtml", "message/x-mhtml", "text/x-mhtml",
    };

    private static Dictionary<string, string> BuildExtTable()
    {
        var m = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string mime, params string[] exts) { foreach (var e in exts) m[e] = mime; }

        Add("text/plain", "txt");
        // Extension only, as upstream has it. The corpus's DocTags streams are named
        // `*.doctags.txt` and so resolve as plain text, which is why none of them reaches the
        // DocTags extractor and why adding a content sniff here would move them.
        Add(XRay.Content.Internal.DocTags.DocTagsMime.MimeType, "doctags");
        Add("text/markdown", "md", "markdown");
        Add("text/x-commonmark", "commonmark");
        Add("text/x-quarto", "qmd");
        Add("text/x-r-markdown", "rmd");
        Add("text/mdx", "mdx");
        Add("text/x-djot", "djot", "dj");
        Add("application/pdf", "pdf");
        Add("text/html", "html", "htm");
        Add("application/xhtml+xml", "xhtml", "xht");
        Add("application/vnd.openxmlformats-officedocument.wordprocessingml.document", "docx");
        Add("application/vnd.ms-word.document.macroEnabled.12", "docm");
        Add("application/vnd.openxmlformats-officedocument.wordprocessingml.template", "dotx");
        Add("application/vnd.ms-word.template.macroEnabled.12", "dotm");
        Add("application/msword", "doc", "dot");
        Add("application/vnd.oasis.opendocument.text", "odt");
        Add("application/vnd.openxmlformats-officedocument.presentationml.presentation", "pptx");
        Add("application/vnd.openxmlformats-officedocument.presentationml.slideshow", "ppsx");
        Add("application/vnd.ms-powerpoint.presentation.macroEnabled.12", "pptm");
        Add("application/vnd.openxmlformats-officedocument.presentationml.template", "potx");
        Add("application/vnd.ms-powerpoint.template.macroEnabled.12", "potm");
        Add("application/vnd.ms-powerpoint", "ppt", "pot", "pps");
        Add("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "xlsx");
        Add("application/vnd.openxmlformats-officedocument.spreadsheetml.template", "xltx");
        Add("application/vnd.ms-excel", "xls", "xlt", "xla");
        Add("application/vnd.ms-excel.sheet.macroEnabled.12", "xlsm");
        Add("application/vnd.ms-excel.sheet.binary.macroEnabled.12", "xlsb");
        Add("application/vnd.ms-excel.addin.macroEnabled.12", "xlam");
        Add("application/vnd.ms-excel.template.macroEnabled.12", "xltm");
        Add("application/vnd.oasis.opendocument.spreadsheet", "ods");
        Add("application/vnd.oasis.opendocument.presentation", "odp");
        Add("application/vnd.dbf", "dbf");
        Add("application/x-hwp", "hwp");
        Add("application/vnd.wordperfect", "wpd", "wp", "wp5", "wp6");
        Add("application/haansofthwpx", "hwpx");
        Add("image/bmp", "bmp");
        Add("image/gif", "gif");
        Add("image/jpeg", "jpg", "jpeg");
        Add("image/png", "png");
        Add("image/tiff", "tiff", "tif");
        Add("image/webp", "webp");
        Add("image/jp2", "jp2", "jpg2");
        Add("image/j2c", "j2c", "j2k", "jpc");
        Add("image/jpx", "jpx");
        Add("image/jpm", "jpm");
        Add("image/mj2", "mj2");
        Add("image/x-jbig2", "jbig2", "jb2");
        Add("image/heic", "heic");
        Add("image/heic-sequence", "heics");
        Add("image/heif", "heif", "hif");
        Add("image/heif-sequence", "heifs");
        Add("image/avif", "avif");
        Add("image/avcs", "avcs");
        Add("image/x-portable-anymap", "pnm");
        Add("image/x-portable-bitmap", "pbm");
        Add("image/x-portable-graymap", "pgm");
        Add("image/x-portable-pixmap", "ppm");
        // Not in upstream's table (its `mime_guess` fallback maps `.psd` to the same type, and
        // nothing extracts it); added for PsdExtractor, an X-Ray addition. `.psb` is the large
        // document variant of the same format.
        Add("image/vnd.adobe.photoshop", "psd", "psb");
        // Not in upstream's table; added for CgmExtractor, an X-Ray addition.
        Add("image/cgm", "cgm");
        // Not in upstream's table; added for WebArchiveExtractor, an X-Ray addition.
        Add(Extractors.WebArchiveExtractor.MhtmlMimeType, "mht", "mhtml");
        Add(Extractors.WebArchiveExtractor.SafariMimeType, "webarchive");
        // Not in upstream's table; added for ProjectExtractor, an X-Ray addition.
        Add(ProjectMimeType, "mpp", "mpt", "mpx");
        Add("text/csv", "csv");
        Add("text/tab-separated-values", "tsv");
        Add("application/json", "json");
        // Geospatial siblings of JSON and XML: each keeps its own MIME so a consumer can tell
        // what it is, and routes to the extractor for the syntax it is written in.
        Add(GeoJsonMimeType, "geojson");
        Add("application/x-ndjson", "jsonl", "ndjson");
        Add("application/yaml", "yaml", "yml");
        Add("application/toml", "toml");
        Add("application/xml", "xml");
        Add(KmlMimeType, "kml");
        Add(KmzMimeType, "kmz");
        Add(GpxMimeType, "gpx");
        Add(GmlMimeType, "gml");
        Add(ShpMimeType, "shp");
        Add(ShapefileZipMimeType, "shz");
        Add(DxfMimeType, "dxf");
        Add(IgesMimeType, "igs", "iges");
        Add(IfcMimeType, "ifc");
        Add(StepMimeType, "stp", "step");
        Add(OdgFlatMimeType, "fodg");
        Add("image/svg+xml", "svg");
        Add("message/rfc822", "eml");
        Add("application/vnd.ms-outlook", "msg");
        Add("application/vnd.ms-outlook-pst", "pst");
        Add("application/zip", "zip");
        Add("application/x-tar", "tar");
        Add("application/gzip", "gz", "tgz");
        Add("application/x-7z-compressed", "7z");
        Add("text/prs.fallenstein.rst", "rst");
        Add("text/asciidoc", "adoc", "asciidoc");
        Add("text/vtt", "vtt");
        Add("text/org", "org");
        Add("application/epub+zip", "epub");
        Add("application/rtf", "rtf");
        Add("application/x-bibtex", "bib");
        Add("application/x-research-info-systems", "ris");
        Add("application/x-pubmed", "nbib");
        Add("application/x-endnote+xml", "enw");
        Add("application/x-fictionbook+xml", "fb2");
        Add("application/xml+opml", "opml");
        Add("application/docbook+xml", "dbk", "docbook", "docbook4", "docbook5");
        Add("application/x-jats+xml", "jats", "nxml");
        Add("application/x-ipynb+json", "ipynb");
        Add("application/x-latex", "tex", "latex");
        Add("text/vnd.typst", "typst", "typ");
        Add("application/x-iwork-pages-sffpages", "pages");
        Add("application/x-iwork-numbers-sffnumbers", "numbers");
        Add("application/x-iwork-keynote-sffkey", "key");
        Add("audio/mpeg", "mp3", "mpga");
        Add("audio/mp4", "m4a");
        Add("audio/wav", "wav");
        Add("audio/webm", "webm");
        Add("video/mp4", "mp4", "mpeg");
        return m;
    }
}
