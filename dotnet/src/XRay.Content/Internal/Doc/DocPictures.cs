using System.Buffers.Binary;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Types;

namespace XRay.Content.Internal.Doc;

/// <summary>
/// JPEG and PNG pictures of a <c>.doc</c> body: inline ones, found through the properties of their character,
/// and floating ones, anchored to a character position and drawn from the document's blip store. Ports
/// <c>extraction/doc/images.rs</c>.
/// </summary>
internal sealed class DocPictures(
    CompoundFile file, byte[] word, byte[] table, int pairs, DocCharacters characters, SecurityLimits limits,
    SecurityBudget budget, List<string> warnings)
{
    private const int AnchorsPair = 40, DrawingsPair = 50, AnchorLength = 26;

    /// <param name="Key">The character position of a floating picture, the stream offset one past an inline one.</param>
    /// <param name="Supported">Not in a table cell or an automatic list.</param>
    internal readonly record struct Position(bool Floating, uint Key, int Paragraph, int Offset, bool Standalone, bool Supported);

    private readonly record struct Source(ArtPicture Picture, byte[] Stream);

    private byte[]? _data;
    private List<ArtRecord> _blocks = new();
    private byte[] _drawings = Array.Empty<byte>();

    public void Read(List<Position> positions, List<DocPicture> pictures)
    {
        var anchors = positions.Exists(p => p.Floating) ? ReadAnchors() : null;
        foreach (var position in positions)
        {
            budget.Step();
            long picture = 0;
            if (position.Floating)
            {
                if (anchors is null || !anchors.TryGetValue(position.Key, out picture))
                {
                    Warn("DOC floating shape has no drawing record; skipped");
                    continue;
                }
                if (picture < 0) Warn("Grouped floating pictures in DOC are not extracted");
                // A line or a text box is no picture; its text comes from the text box story.
                if (picture <= 0) continue;
            }
            if (!position.Supported)
            {
                Warn("Pictures in DOC table cells or automatic lists are not extracted");
                continue;
            }

            Source source;
            if (position.Floating) source = Floating(picture);
            else if (characters.PictureAt(position.Key) is { } location) source = Inline(location);
            else
            {
                Warn("DOC picture has no supported live character-property reference; skipped");
                continue;
            }

            if (!source.Picture.IsImage)
            {
                Warn(source.Picture.Unsupported
                    ? "DOC embedded picture is malformed or uses an unsupported image format; skipped"
                    : "DOC embedded picture holds no image data; skipped");
                continue;
            }
            if (pictures.Count >= limits.MaxFilesInArchive)
            {
                LimitWarnings.Note("max_files_in_archive", "doc",
                    $"Only the first {LimitWarnings.Number(limits.MaxFilesInArchive)} pictures were kept (max_files_in_archive).");
                break;
            }
            // Every anchor of one picture gets its own copy, so every copy counts.
            if (!budget.TryAccountText(source.Picture.End - source.Picture.Start))
            {
                LimitWarnings.Note("doc_picture_bytes", "doc",
                    $"Pictures past a total of {LimitWarnings.Number(limits.MaxContentSize)} bytes were left out (max_content_size).");
                break;
            }
            pictures.Add(new DocPicture(position.Paragraph, position.Offset, position.Standalone, new ExtractedImage
            {
                Data = source.Stream[source.Picture.Start..source.Picture.End],
                Format = source.Picture.Format!,
                ImageIndex = (uint)pictures.Count,
            }));
        }
    }

    private void Warn(string message) => warnings.Add(message);

    /// <summary>A <c>PICF</c> in the <c>Data</c> stream: a header, a name for a linked picture, then the records.</summary>
    private Source Inline(uint location)
    {
        const int headerLength = 68, shape = 100, shapeFile = 102;
        _data ??= file.TryReadStream("/Data") ?? Array.Empty<byte>();
        if (location + 8L > _data.Length) return new(ArtPicture.Unreadable, _data);
        var header = _data.AsSpan((int)location);
        long length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        int start = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]), kind = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        if (start < headerLength || length <= start || length > header.Length || kind is not (shape or shapeFile))
            return new(ArtPicture.Unreadable, _data);
        if (kind == shapeFile) start += 1 + header[start];
        return start > length
            ? new(ArtPicture.Unreadable, _data)
            : new(OfficeArt.FindPicture(_data, (int)location + start, (int)(location + length), budget), _data);
    }

    private Source Floating(long picture)
    {
        if (picture > _blocks.Count) return new(ArtPicture.Unreadable, _drawings);
        var (found, stream) = OfficeArt.BlockPicture(_drawings, _blocks[(int)picture - 1], word, budget);
        return new(found, stream);
    }

    /// <summary>What the shape anchored at each character position displays; null when it cannot be read.</summary>
    private Dictionary<uint, long>? ReadAnchors()
    {
        if (DocPapx.Pair(word, table, pairs, AnchorsPair) is not var (start, length)
            || length < 8 + AnchorLength || (length - 4) % (4 + AnchorLength) != 0
            || DocPapx.Pair(word, table, pairs, DrawingsPair) is not var (drawings, drawingsLength))
            return null;
        _drawings = table[drawings..(drawings + drawingsLength)];
        if (OfficeArt.RecordAt(_drawings, 0, _drawings.Length) is not { Type: OfficeArt.DrawingGroup } group
            || MainDrawing(group.End) is not { } drawing)
            return null;

        _blocks = OfficeArt.FileBlocks(_drawings, group);
        var shapes = OfficeArt.ShapePictures(_drawings, drawing, budget);
        var anchors = new Dictionary<uint, long>();
        int count = (length - 4) / (4 + AnchorLength);
        for (int i = 0; i < count; i++)
        {
            budget.Step();
            uint shape = OleUtil.U32(table, start + 4 * (count + 1) + AnchorLength * i);
            if (shapes.TryGetValue(shape, out long picture)) anchors.TryAdd(OleUtil.U32(table, start + i * 4), picture);
        }
        return anchors;
    }

    /// <summary>The drawing of the body: each drawing after the group is preceded by a byte that says whose it is.</summary>
    private ArtRecord? MainDrawing(int at)
    {
        while (at < _drawings.Length && OfficeArt.RecordAt(_drawings, at + 1, _drawings.Length) is { } drawing)
        {
            budget.Step();
            if (_drawings[at] == 0 && drawing.Type == OfficeArt.Drawing) return drawing;
            at = drawing.End;
        }
        return null;
    }
}
