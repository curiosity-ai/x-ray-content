using System.IO.Compression;
using XRay.Content.Core;
using XRay.Content.Internal.Archive;
using XRay.Content.Internal.Cfb;
using XRay.Content.Types;

namespace XRay.Content.Internal.Ppt;

/// <summary>
/// Pictures and embedded documents of a <c>.ppt</c>, with the slide that shows them. Ports
/// <c>picture_slide_numbers</c> and <c>extract_pictures_from_stream</c> of <c>extraction/ppt/mod.rs</c>, and
/// <c>extraction/ppt/embedded.rs</c>.
/// </summary>
internal sealed class PptObjects
{
    private const int ObjectList = 0x0409, Embed = 0x0FCC, ObjectAtom = 0x0FC3, ObjectStorage = 0x1011, ObjectReference = 0x0BC1;
    private const string ObjectsSource = "ppt_embedded_objects";
    private const int MaxPicture = 100 * 1024 * 1024;

    private readonly byte[] _stream;
    private readonly PptLive? _live;
    private readonly SecurityLimits _limits;
    private readonly SecurityBudget _budget;
    private readonly List<ProcessingWarning> _warnings;
    private readonly List<ArtRecord> _records = new();

    /// <summary>The first slide that shows each picture of the blip store, and each embedded object.</summary>
    private readonly Dictionary<uint, uint> _slideByPicture = new(), _slideByObject = new();

    public PptObjects(byte[] stream, PptLive? live, SecurityLimits limits, SecurityBudget budget, List<ProcessingWarning> warnings)
    {
        (_stream, _live, _limits, _budget, _warnings) = (stream, live, limits, budget, warnings);
        OfficeArt.Collect(stream, 0, stream.Length, _records);

        uint number = 0, counted = 0;
        int end = 0;
        foreach (var record in _records)
        {
            Cancel.ThrowIfRequested();
            if (record.Start >= end) number = 0;
            if (record.Type == PptReader.RtSlide)
            {
                uint live0 = 0;
                bool counts = live is null || live.NumberByOffset.TryGetValue(record.HeaderStart, out live0);
                if (counts) (number, end) = (live is null ? ++counted : live0, record.End);
            }
            if (number == 0) continue;
            if (record.Type == ObjectReference && record.End - record.Start >= 4)
                AddFirst(_slideByObject, OfficeArt.U32(stream, record.Start)!.Value, number);
            else if (OfficeArt.PictureIndex(stream, record) is { } picture)
                AddFirst(_slideByPicture, picture, number);
        }

        static void AddFirst(Dictionary<uint, uint> slides, uint key, uint slide)
        {
            if (!slides.TryGetValue(key, out uint first) || slide < first) slides[key] = slide;
        }
    }

    private void Warn(string message, string source = "ppt") =>
        _warnings.Add(new ProcessingWarning { Source = source, Message = message });

    /// <summary>The JPEG, PNG and DIB pictures of the <c>Pictures</c> stream.</summary>
    public List<ExtractedImage> Pictures(byte[] pictures)
    {
        // A blip store names a picture by where it starts in the stream.
        var slides = new Dictionary<uint, uint>();
        uint index = 0;
        foreach (var record in _records)
        {
            if (OfficeArt.Delay(_stream, record) is not { } delay) continue;
            index++;
            if (_slideByPicture.TryGetValue(index, out uint slide) && (!slides.TryGetValue(delay, out uint first) || slide < first))
                slides[delay] = slide;
        }

        var images = new List<ExtractedImage>();
        int position = 0;
        while (position + 8 <= pictures.Length)
        {
            if (!_budget.Continue()) break;
            if (OfficeArt.RecordAt(pictures, position, pictures.Length) is not { } record)
            {
                Warn("Pictures stream ended with a truncated record; the remaining embedded images were not extracted");
                break;
            }
            position = record.End;
            if (OfficeArt.RasterFormat(record.Type) is not { } format) continue;
            int start = record.Start + OfficeArt.PictureHeaderLength(record.Instance), length = record.End - start;
            if (length == 0) continue;
            if (length is < 0 or > MaxPicture)
            {
                Warn($"Embedded picture at offset {record.HeaderStart} "
                    + (length < 0 ? "is shorter than its header" : $"({length} bytes) exceeds the {MaxPicture}-byte size cap") + "; skipped");
                continue;
            }
            if (images.Count >= _limits.MaxFilesInArchive)
            {
                LimitWarnings.Note("max_files_in_archive", "ppt",
                    $"Only the first {LimitWarnings.Number(_limits.MaxFilesInArchive)} pictures were kept (max_files_in_archive).");
                break;
            }
            images.Add(new ExtractedImage
            {
                Data = pictures[start..record.End],
                Format = format,
                ImageIndex = (uint)images.Count,
                PageNumber = slides.TryGetValue((uint)record.HeaderStart, out uint number) ? number : null,
            });
        }
        return images;
    }

    /// <summary>Extract the Word, Excel and other documents embedded in the deck.</summary>
    public List<ArchiveEntry> EmbeddedDocuments(ExtractionConfig config)
    {
        long maxObject = config.Pdf?.MaxEmbeddedFileBytes ?? _limits.MaxArchiveSize, remaining = _limits.MaxArchiveSize;
        var children = new List<ArchiveEntry>();
        long read = 0, skipped = 0;
        foreach (var (id, storage) in Storages())
        {
            if (read >= _limits.MaxFilesInArchive)
            {
                skipped++;
                continue;
            }
            read++;
            string path = _slideByObject.TryGetValue(id, out uint slide) ? $"slide{slide}/oleObject{id}.bin" : $"oleObject{id}.bin";
            if (ReadStorage(storage, path, Math.Min(maxObject, remaining)) is not { } data) continue;
            remaining -= data.Length;
            if (Identify(data) is not var (document, mime))
            {
                Warn($"Skipped embedded object '{path}': format identification not supported", ObjectsSource);
                continue;
            }
            if (ArchiveDocument.TryExtractChild(path, document, mime, config, ObjectsSource, _warnings) is { } child) children.Add(child);
        }
        if (skipped > 0) Warn($"Skipped {skipped} embedded object(s): the limit of {_limits.MaxFilesInArchive} files was reached");
        return children;
    }

    /// <summary>The storages of the current document's embedded objects; all of the stream's without a persist chain.</summary>
    private IEnumerable<(uint Id, ArtRecord Storage)> Storages()
    {
        if (_live is null)
        {
            uint count = 0;
            foreach (var record in _records)
                if (record.Type == ObjectStorage) yield return (++count, record);
            yield break;
        }

        var document = _live.Document;
        int listEnd = 0, embedEnd = 0;
        bool listSeen = false;
        foreach (var record in _records)
        {
            if (record.Start < document.Start || record.End > document.End) continue;
            if (record.Type == ObjectList && !listSeen) (listSeen, listEnd) = (true, record.End);
            else if (record.Type == Embed && record.Start < listEnd) embedEnd = record.End;
            else if (record.Type == ObjectAtom && record.Start < embedEnd)
            {
                embedEnd = 0;
                // A linked object, type 1, keeps only its picture.
                if (record.End - record.Start < 24 || OfficeArt.U32(_stream, record.Start + 4) != 0) continue;
                uint id = OfficeArt.U32(_stream, record.Start + 8)!.Value, reference = OfficeArt.U32(_stream, record.Start + 16)!.Value;
                if (_live.Offsets.TryGetValue(reference, out uint offset)
                    && OfficeArt.RecordAt(_stream, offset, _stream.Length) is { Type: ObjectStorage } storage)
                    yield return (id, storage);
                else
                    Warn($"Skipped embedded object {id}: persist id {reference} names no object storage");
            }
        }
    }

    /// <summary>A storage's compound file; instance 1 is a length and a zlib stream.</summary>
    private byte[]? ReadStorage(ArtRecord storage, string path, long limit)
    {
        if (storage.Instance != 1)
        {
            if (storage.End - storage.Start <= limit) return _stream[storage.Start..storage.End];
        }
        else if (OfficeArt.U32(_stream, storage.Start) is { } declared && storage.End - storage.Start >= 4)
        {
            try
            {
                using var data = new MemoryStream();
                using var inflate = new ZLibStream(new MemoryStream(_stream, storage.Start + 4, storage.End - storage.Start - 4), CompressionMode.Decompress);
                if (declared <= limit && Cancel.CopyBounded(inflate, data, limit)) return data.ToArray();
            }
            catch (InvalidDataException)
            {
                Warn($"Skipped embedded object '{path}': its data cannot be decompressed");
                return null;
            }
        }
        else
        {
            return null;
        }
        Warn($"Skipped embedded object '{path}': its size exceeds the limit of {limit} bytes");
        return null;
    }

    /// <summary>What a compound file holds: a package, or a legacy Office document, which it then is itself.</summary>
    private static (byte[] Document, string Mime)? Identify(byte[] data)
    {
        CompoundFile file;
        try
        {
            file = CompoundFile.Open(data);
        }
        catch (Exception) when (Cancel.NotCancelling)
        {
            return null;
        }
        if (file.TryReadStream("/Package") is { } package)
            return package.Length > 0 && Mime.DetectMimeTypeFromBytes(package) is { } mime ? (package, mime) : null;
        if (file.Exists("/WordDocument")) return (data, "application/msword");
        if (file.Exists("/PowerPoint Document")) return (data, "application/vnd.ms-powerpoint");
        return file.Exists("/Workbook") || file.Exists("/Book") ? (data, "application/vnd.ms-excel") : null;
    }
}
