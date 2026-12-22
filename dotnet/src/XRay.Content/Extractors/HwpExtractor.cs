using System.IO.Compression;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Internal.Hwp;
using XRay.Content.Internal.Imaging;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Hangul Word Processor 5.0 (.hwp) extractor. Ports <c>extractors/hwp.rs</c> + <c>extraction/hwp/*</c>:
/// opens the OLE/CFB container, reads the FileHeader flags, inflates the BodyText/SectionN streams (raw
/// deflate, zlib fallback) within the security limits, and emits their paragraphs, headings (outline
/// level &gt; 0), equations and tables, then the pictures under BinData, and the summary information.
/// </summary>
public sealed class HwpExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/x-hwp" };

    private static readonly byte[] Signature = Encoding.ASCII.GetBytes("HWP Document File");

    private const string WarningSource = "hwp";

    private struct CharShape { public bool Bold, Italic, Underline; }

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var limits = config.SecurityLimits ?? new SecurityLimits();
        var comp = CompoundFile.Open(content);

        byte[] header = comp.TryReadStream("/FileHeader")
            ?? throw new InvalidDataException("Stream 'FileHeader' not found");
        if (header.Length < 256) throw new InvalidDataException("FileHeader must be at least 256 bytes");
        if (!header.AsSpan().StartsWith(Signature)) throw new InvalidDataException("Invalid HWP signature");
        uint flags = OleUtil.U32(header, 36);
        if ((flags & 0x02) != 0) throw new InvalidDataException("Password-encrypted HWP documents are not supported");
        bool compressed = (flags & 0x01) != 0;

        var warnings = new List<string>();
        var b = new InternalDocumentBuilder("hwp");
        // Everything the streams inflate to, sections and pictures, counts toward one total.
        long budget = limits.MaxArchiveSize;

        byte[]? docInfo = comp.TryReadStream("/DocInfo");
        var charShapes = docInfo is null ? new List<CharShape>() : ReadCharShapes(docInfo);

        // Compound-file paths are absolute, so they are made relative before a prefix is looked for.
        var streams = comp.Walk().Where(e => e.IsStream).Select(e => e.Path.TrimStart('/')).ToList();
        streams.Sort(StringComparer.Ordinal);

        bool anySection = false;
        var padding = new TablePadding();
        foreach (string path in streams)
        {
            if (!path.StartsWith("BodyText/Section", StringComparison.Ordinal) || comp.TryReadStream(path) is not { } data) continue;
            if (compressed)
            {
                long limit = Math.Min(limits.MaxContentSize, budget);
                // A section is a run of records, so the start of one can be read without its end.
                var inflated = Inflate(data, limit, ref budget, out bool tooLarge, keepStart: true);
                if (tooLarge)
                    LimitWarnings.Note("max_content_size", "security_limits",
                        $"A section of the document unpacks to more than {LimitWarnings.Number(limit)} bytes (max_content_size, "
                        + "max_archive_size); it was read up to there. Raise the limit to extract the rest.");
                data = inflated ?? data;
            }
            anySection = true;
            foreach (var block in HwpBody.Read(data, path, warnings, padding))
            {
                Cancel.ThrowIfRequested();
                if (block.Table is { } table) b.PushTableFromCells(table, null, null);
                else PushParagraph(b, block.Paragraph!, charShapes);
            }
        }
        if (!anySection) throw new InvalidDataException("no BodyText sections found in HWP document");

        uint imageIndex = 0;
        foreach (var (path, data) in ReadPictures(comp, streams, docInfo, compressed, limits, budget, warnings))
        {
            b.PushImage(null, new ExtractedImage
            {
                Data = data,
                Format = ImageFormats.Detect(data),
                ImageIndex = imageIndex++,
                SourcePath = path,
            }, null, null);
        }

        if (comp.TryReadStream("/\x05HwpSummaryInformation") is { } summary) b.SetMetadata(ReadSummary(summary));
        foreach (string warning in warnings) b.AddWarning(new ProcessingWarning { Source = WarningSource, Message = warning });

        var doc = b.Build();
        if (doc.Elements.Count == 0)
            throw new InvalidDataException("no BodyText sections found in HWP document");
        doc.MimeType = mimeType;
        return doc;
    }

    private static void PushParagraph(InternalDocumentBuilder b, HwpParagraph paragraph, List<CharShape> shapes)
    {
        string text = paragraph.Text;
        if (text.Length == 0) return;

        // A paragraph that is one equation and nothing else is a formula; math inside a sentence stays there.
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length > 2 && trimmed[0] == '$' && trimmed[^1] == '$' && !trimmed[1..^1].Contains('$'))
        {
            b.PushFormula(trimmed[1..^1].ToString(), null, null);
            return;
        }

        var annotations = ApplyCharShapes(text, paragraph.CharShapes, shapes);
        if (paragraph.OutlineLevel > 0)
        {
            uint idx = b.PushHeading(paragraph.OutlineLevel, text, null, null);
            if (annotations.Count > 0) b.SetAnnotations(idx, annotations);
        }
        else
        {
            b.PushParagraph(text, annotations, null, null);
        }
    }

    // ── pictures ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The streams under BinData. Each is compressed or stored as its DocInfo record says, else as the
    /// document is. One that cannot be read is named in a warning and skipped.
    /// </summary>
    private static IEnumerable<(string Path, byte[] Data)> ReadPictures(
        CompoundFile comp, List<string> streams, byte[]? docInfo, bool compressed, SecurityLimits limits, long budget, List<string> warnings)
    {
        const string folder = "BinData/";
        var paths = streams.Where(p => p.StartsWith(folder, StringComparison.Ordinal)).ToList();
        if (paths.Count == 0) yield break;

        var settings = new Dictionary<int, bool>();
        if (docInfo is not null)
        {
            var info = docInfo;
            if (compressed)
            {
                long limit = Math.Min(limits.MaxContentSize, budget);
                info = Inflate(docInfo, limit, ref budget, out bool tooLarge) ?? docInfo;
                if (tooLarge) warnings.Add("HWP DocInfo exceeds the size limit; pictures follow the document's compression setting");
            }
            settings = ReadPictureSettings(info);
        }

        foreach (string path in paths)
        {
            Cancel.ThrowIfRequested();
            byte[] data = comp.TryReadStream(path) ?? [];
            if (data.Length == 0)
            {
                warnings.Add($"HWP picture '{path}' is empty and was skipped");
                continue;
            }

            bool? setting = PictureId(path[folder.Length..]) is { } id && settings.TryGetValue(id, out bool stated) ? stated : null;
            bool isPicture = ImageFormats.Detect(data) != ImageFormats.Unknown;
            // Without a setting of its own, a stream that already is a picture was stored.
            if (!(setting ?? compressed) || (setting is null && isPicture))
            {
                yield return (path, data);
                continue;
            }

            byte[]? inflated = Inflate(data, Math.Min(limits.MaxContentSize, budget), ref budget, out bool large);
            if (inflated is not null) yield return (path, inflated);
            else if (large) warnings.Add($"HWP picture '{path}' exceeds the size limit and was skipped");
            else if (isPicture) yield return (path, data);
            else warnings.Add($"HWP picture '{path}' is marked compressed but holds no complete deflate data and was skipped");
        }
    }

    /// <summary>Whether each BinData item states that it is compressed (true) or stored (false), by its id.
    /// Ports <c>parse_bin_data_compression</c>.</summary>
    private static Dictionary<int, bool> ReadPictureSettings(byte[] docInfo)
    {
        var settings = new Dictionary<int, bool>();
        foreach (var record in HwpRecord.ReadAll(docInfo, out _))
        {
            if (record.Tag != HwpRecord.BinData || record.Length < 4) continue;
            int properties = OleUtil.U16(docInfo, record.Start);
            // Embedded and storage items have a stream; a linked one (0) has none.
            if ((properties & 0xF) is not (1 or 2)) continue;
            int id = OleUtil.U16(docInfo, record.Start + 2);
            if (((properties >> 4) & 3) is var stated and (1 or 2)) settings[id] = stated == 1;
        }
        return settings;
    }

    /// <summary>The id in a stream name such as <c>BIN000A.png</c>, which is hexadecimal.</summary>
    private static int? PictureId(string name)
    {
        if (!name.StartsWith("BIN", StringComparison.Ordinal)) return null;
        string digits = name[3..].Split('.')[0];
        return ushort.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out ushort id) ? id : null;
    }

    // ── DocInfo and summary information ───────────────────────────────────────

    private static List<CharShape> ReadCharShapes(byte[] docInfo)
    {
        var shapes = new List<CharShape>();
        foreach (var record in HwpRecord.ReadAll(docInfo, out _))
        {
            if (record.Tag != HwpRecord.CharShapeInfo || record.Length < 4) continue;
            uint attributes = OleUtil.U32(docInfo, record.Start);
            shapes.Add(new CharShape
            {
                Bold = (attributes & 0x01) != 0,
                Italic = (attributes & 0x02) != 0,
                Underline = (attributes & 0x04) != 0,
            });
        }
        return shapes;
    }

    private static Metadata ReadSummary(byte[] data)
    {
        var summary = new OleUtil.OleMetadata();
        OleUtil.ParseSummaryInfo(data, summary);
        var metadata = new Metadata
        {
            Title = summary.Title,
            Subject = summary.Subject,
            CreatedAt = summary.Created,
            ModifiedAt = summary.Modified,
        };
        if (summary.Author is not null) metadata.Authors = [summary.Author];
        // One free-form string, whose separator the format does not state.
        if (summary.Keywords is not null) metadata.Keywords = [summary.Keywords];
        if (summary.LastAuthor is not null)
            metadata.Additional["last_author"] = JsonSerializer.SerializeToElement(summary.LastAuthor);
        return metadata;
    }

    private static List<TextAnnotation> ApplyCharShapes(string text, List<(uint Position, int Shape)> runs, List<CharShape> shapes)
    {
        var annotations = new List<TextAnnotation>();
        if (runs.Count == 0 || shapes.Count == 0) return annotations;

        // Byte offset of each char (UTF-8), matching Rust's char_indices over a UTF-8 string.
        var charByteOffsets = new List<int>(text.Length);
        int running = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            charByteOffsets.Add(running);
            running += rune.Utf8SequenceLength;
        }
        int totalChars = charByteOffsets.Count;
        int totalBytes = running;

        var sorted = runs.OrderBy(r => r.Position).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            uint startPos = sorted[i].Position;
            int shapeIdx = sorted[i].Shape;
            uint endPos = i + 1 < sorted.Count ? sorted[i + 1].Position : (uint)totalChars;
            if (shapeIdx >= shapes.Count) continue;
            var shape = shapes[shapeIdx];

            int startByte = startPos < charByteOffsets.Count ? charByteOffsets[(int)startPos] : totalBytes;
            int endByte = endPos < charByteOffsets.Count ? charByteOffsets[(int)endPos] : totalBytes;
            if (startByte >= endByte) continue;

            if (shape.Bold) annotations.Add(new TextAnnotation { Start = (uint)startByte, End = (uint)endByte, Kind = AnnotationKind.Bold });
            if (shape.Italic) annotations.Add(new TextAnnotation { Start = (uint)startByte, End = (uint)endByte, Kind = AnnotationKind.Italic });
            if (shape.Underline) annotations.Add(new TextAnnotation { Start = (uint)startByte, End = (uint)endByte, Kind = new AnnotationKind { Which = AnnotationKind.Tag.Underline } });
        }
        return annotations;
    }

    /// <summary>
    /// Inflate a stream, as raw deflate or else as zlib. Null when it is neither, or when it holds more
    /// than <paramref name="limit"/>. What was inflated comes off <paramref name="budget"/> either way.
    /// </summary>
    private static byte[]? Inflate(byte[] data, long limit, ref long budget, out bool tooLarge, bool keepStart = false)
    {
        tooLarge = false;
        // A zlib stream has a two-byte header before the same data.
        foreach (int skip in (ReadOnlySpan<int>)[0, 2])
        {
            if (data.Length <= skip) break;
            using var input = new MemoryStream(data, skip, data.Length - skip);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            try
            {
                tooLarge = !Cancel.CopyBounded(deflate, output, limit);
                if (tooLarge) return keepStart ? output.ToArray() : null;
                if (output.Length > 0) return output.ToArray();
            }
            catch (InvalidDataException) { }
            finally { budget -= output.Length; }
        }
        return null;
    }
}
