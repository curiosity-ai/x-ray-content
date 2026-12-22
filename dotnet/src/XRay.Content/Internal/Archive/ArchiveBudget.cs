using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

/// <summary>
/// What is left of the archive limits while an archive is read, shared with the archives inside it:
/// otherwise each level would multiply what one file may unpack to.
/// </summary>
/// <remarks>
/// Nothing here fails the archive. An entry that is over a limit is left out, a warning names it, and
/// the entries after it are still read where they fit.
/// </remarks>
internal sealed class ArchiveBudget
{
    /// <summary>
    /// The most deflate can achieve. An entry that declares more than this many times its packed size
    /// is lying, so no buffer is sized on its word.
    /// </summary>
    private const long MaxDeflateRatio = 1032;

    /// <summary>
    /// Characters of text the documents inside an archive may come to, or five times
    /// <see cref="SecurityLimits.MaxContentSize"/> where that is more. The archive is one entry at a time
    /// in memory, but every document made from it stays, at some twenty bytes to a character: two
    /// gigabytes of text files would need forty. This is as much text as the archive limit let through
    /// when it was 500 MB, and needs about ten.
    /// </summary>
    internal const long MinTextAllowance = 500L * 1024 * 1024;

    private const string Source = "archive_extraction";

    private static readonly AsyncLocal<ArchiveBudget?> Ambient = new();

    private readonly long _maxBytes, _maxFiles, _maxRatio, _maxText;
    private long _bytes, _files, _text;

    public ArchiveBudget(SecurityLimits limits)
    {
        Limits = limits;
        _maxBytes = limits.MaxArchiveSize;
        _maxFiles = limits.MaxFilesInArchive;
        _maxRatio = limits.MaxCompressionRatio;
        _maxText = Math.Max(MinTextAllowance, Math.Min(limits.MaxContentSize, long.MaxValue / 5) * 5);
    }

    public SecurityLimits Limits { get; }

    /// <summary>The allowance for one archive: the enclosing archive's, or a new one.</summary>
    public static Scope Enter(SecurityLimits? limits)
    {
        var outer = Ambient.Value;
        var budget = outer ?? new ArchiveBudget(limits ?? new SecurityLimits());
        Ambient.Value = budget;
        return new Scope(budget, outer);
    }

    /// <summary>
    /// Bytes that may still be unpacked, at most what one array holds: an entry is handed to its
    /// extractor as one.
    /// </summary>
    public long BytesLeft => Math.Clamp(_maxBytes - _bytes, 0, Array.MaxLength);

    public void Charge(long bytes) => _bytes += bytes;

    /// <summary>Whether the documents extracted so far leave room for another, which a warning names if not.</summary>
    public bool HasRoomForText(string path)
    {
        if (_text < _maxText) return true;
        LimitWarnings.NoteItem("max_archive_text", Source,
            $"The files extracted came to {LimitWarnings.Number(_maxText)} characters of text, all that is kept in memory "
            + "for one archive; these files were listed but not extracted", path);
        return false;
    }

    public void ChargeText(long characters) => _text += characters;

    /// <summary>
    /// Claim room for one entry, false once the limit is reached. <paramref name="total"/> is how many
    /// the archive has.
    /// </summary>
    public bool TryTakeFile(long total)
    {
        if (_files < _maxFiles) { _files++; return true; }
        LimitWarnings.Note("max_files_in_archive", Source,
            $"The archive has {LimitWarnings.Number(total)} entries. Reading stopped at the limit of "
            + $"{LimitWarnings.Number(_maxFiles)} (max_files_in_archive, nested archives included); "
            + "the rest were neither listed nor extracted. Raise the limit to extract them.");
        return false;
    }

    /// <summary>Whether an entry compresses so well that it is taken for a bomb, which a warning then says.</summary>
    public bool IsSuspicious(string path, long packed, long unpacked)
    {
        // As in ZipBombValidator: a small entry is harmless at any ratio, and one that claims to
        // unpack from nothing is not.
        if (unpacked == 0 || (packed > 0 && (unpacked < ZipBombValidator.RatioFloor
            || unpacked <= (double)_maxRatio * packed))) return false;
        LimitWarnings.NoteItem("max_compression_ratio", Source,
            $"Entries that compress better than {LimitWarnings.Number(_maxRatio)}:1 (max_compression_ratio) "
            + "were taken for a ZIP bomb and skipped", path);
        return true;
    }

    /// <summary>Record that an entry did not fit in the unpacked size.</summary>
    public void NoteTooLarge(string path) => LimitWarnings.NoteItem("max_archive_size", Source,
        $"The archive unpacks to more than {LimitWarnings.Number(_maxBytes)} bytes (max_archive_size, nested "
        + "archives included), or an entry to more than fits in memory; these entries were not extracted", path);

    /// <summary>Record that a stream was cut at the unpacked size and its start kept.</summary>
    public void NoteCut(string path, long kept) => LimitWarnings.Note("max_archive_size", Source,
        $"Unpacking '{path}' stopped after {LimitWarnings.Number(kept)} bytes, at the limit of "
        + $"{LimitWarnings.Number(_maxBytes)} (max_archive_size); what was unpacked up to there was kept.");

    /// <summary>
    /// Read a stream to its end into an array of exactly its size, without a second copy when it is as
    /// long as declared.
    /// </summary>
    public static byte[] ReadToEnd(Stream source, long declared, long packed)
    {
        ReadBounded(source, long.MaxValue, SizeHint(declared, packed), out byte[] data);
        return data;
    }

    /// <summary>How large a buffer to start with for data that says it is <paramref name="declared"/> bytes.</summary>
    public static int SizeHint(long declared, long packed) =>
        (int)Math.Clamp(declared, 0, Math.Min(Array.MaxLength, Math.Max(0, packed) * MaxDeflateRatio));

    /// <summary>
    /// Read at most <paramref name="max"/> bytes. False when there were more, with the first
    /// <paramref name="max"/> in <paramref name="data"/>.
    /// </summary>
    public static bool ReadBounded(Stream source, long max, int sizeHint, out byte[] data)
    {
        var buffer = new byte[Math.Min(sizeHint, max)];
        int length = 0;
        while (true)
        {
            Cancel.ThrowIfRequested();
            if (length == buffer.Length)
            {
                // Full: it may be the end, which one more byte tells without growing the buffer.
                int next = source.ReadByte();
                if (next < 0) break;
                if (length >= max) { data = buffer; return false; }
                long grown = Math.Min(Math.Max(length * 2L, 81920), Math.Min(max, Array.MaxLength));
                if (grown <= length) throw new InvalidDataException("An archive entry is larger than an array can hold");
                Array.Resize(ref buffer, (int)grown);
                buffer[length++] = (byte)next;
                continue;
            }
            int read = source.Read(buffer, length, Math.Min(buffer.Length - length, 1 << 20));
            if (read <= 0) break;
            length += read;
        }
        if (length != buffer.Length) Array.Resize(ref buffer, length);
        data = buffer;
        return true;
    }

    internal readonly struct Scope(ArchiveBudget budget, ArchiveBudget? outer) : IDisposable
    {
        public ArchiveBudget Budget => budget;
        public void Dispose() => Ambient.Value = outer;
    }
}
