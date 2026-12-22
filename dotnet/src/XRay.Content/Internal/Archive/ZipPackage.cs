using System.IO.Compression;
using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

/// <summary>
/// A document format that is a ZIP inside (Office, OpenDocument, EPUB, HWPX, iWork), read within the
/// archive limits of <see cref="SecurityLimits"/>.
/// </summary>
/// <remarks>
/// <para>
/// A part over a limit cannot be opened: <see cref="ZipPart.Open"/>, or a read from the stream it
/// returned, throws <see cref="SecurityException"/>. That is recorded as a warning first, so a reader
/// that can do without the part (a picture, a chart, one slide) catches the exception and goes on, and
/// the reader of the part that holds the body lets it pass and the file is refused. Refusing is the
/// better answer there: half of an XML part is not XML, and a document that comes back empty with a
/// warning looks like an empty document.
/// </para>
/// <para>
/// <strong>The compression ratio says little about such a part.</strong> Deflate tops out near 1032:1,
/// and ordinary XML gets close. In our corpus (1,023 files) <c>word/document.xml</c> reaches 117:1.
/// Written by Excel's rules, a sheet of a million equal cells is 13:1 with cell references and 400:1
/// without them (21 MB), a million styled blanks per column block 505:1 (160 MB), 500,000 equal Word
/// paragraphs 294:1 (42 MB). All of those are files somebody may want read, and the largest unpacks to
/// 160 MB. So the ratio counts only for a part of <see cref="RatioFloor"/> or more, and then at
/// <see cref="RatioFactor"/> times what an archive entry is allowed. Below that the ceiling on
/// unpacked bytes does the work, whatever the ratio.
/// </para>
/// </remarks>
internal sealed class ZipPackage : IDisposable
{
    /// <summary>Unpacked size below which a part's compression ratio is of no interest.</summary>
    internal const long RatioFloor = 256L << 20;

    /// <summary>How much better than an archive entry a part of an Office file may compress.</summary>
    internal const long RatioFactor = 5;

    /// <summary>
    /// The largest part that is read into memory whole, to be parsed as a tree. The tree takes up to
    /// twenty times the part (2.2 GB for 110 MB of Word text), so this is as much as a process can be expected to have. The largest one in our
    /// corpus is 15 MB. Parts that grow with a workbook are streamed and not subject to it.
    /// </summary>
    internal const long MaxTreeBytes = 512L << 20;

    private readonly ZipArchive _archive;
    private readonly long _maxBytes;
    private readonly double _maxRatio;
    private readonly long _maxTree;
    private readonly Dictionary<string, ZipPart> _byName = new(StringComparer.Ordinal);
    private long _unpacked;

    public ZipPackage(byte[] bytes, SecurityLimits? limits, long maxTreeBytes = MaxTreeBytes)
    {
        limits ??= new SecurityLimits();
        _maxBytes = limits.MaxArchiveSize;
        _maxRatio = (double)limits.MaxCompressionRatio * RatioFactor;
        _maxTree = maxTreeBytes;
        _archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);

        var entries = _archive.Entries;
        var parts = new List<ZipPart>((int)Math.Min(entries.Count, Math.Max(0, limits.MaxFilesInArchive)));
        foreach (var entry in entries)
        {
            Cancel.Every(parts.Count, 0xFFF);
            if (parts.Count >= limits.MaxFilesInArchive)
            {
                LimitWarnings.Note("max_files_in_archive", "archive_extraction",
                    $"The file consists of {LimitWarnings.Number(entries.Count)} parts, over the limit of "
                    + $"{LimitWarnings.Number(limits.MaxFilesInArchive)} (max_files_in_archive); the ones after it were not read.");
                break;
            }
            var part = new ZipPart(this, entry);
            parts.Add(part);
            // The first of two parts with one name, as ZipArchive.GetEntry has it.
            _byName.TryAdd(entry.FullName, part);
        }
        Entries = parts;
    }

    /// <summary>The parts, in archive order.</summary>
    public IReadOnlyList<ZipPart> Entries { get; }

    public ZipPart? GetEntry(string name) => _byName.GetValueOrDefault(name);

    public void Dispose() => _archive.Dispose();

    /// <summary>Refuse a part on what the directory says of it, before anything is unpacked.</summary>
    private void Admit(ZipArchiveEntry entry, long ceiling)
    {
        long size = entry.Length;
        // The directory is only what the file claims, which is enough to refuse it early. What is
        // really unpacked is counted by the stream. .NET stops inflating at the declared size.
        if (size > ceiling) throw OverCeiling(entry.FullName, ceiling);
        if (size >= RatioFloor && size > _maxRatio * Math.Max(1, entry.CompressedLength))
        {
            LimitWarnings.NoteItem("max_compression_ratio", "archive_extraction",
                $"Parts that compress better than {LimitWarnings.Number((long)_maxRatio)}:1 were taken for a ZIP bomb and "
                + $"not read ({RatioFactor} times max_compression_ratio, for parts of 256 MB and more)", entry.FullName);
            throw SecurityException.ZipBomb((ulong)entry.CompressedLength, (ulong)size,
                size / (double)Math.Max(1, entry.CompressedLength));
        }
    }

    private SecurityException OverCeiling(string part, long ceiling)
    {
        if (ceiling < _maxBytes)
            LimitWarnings.NoteItem("max_part_size", "archive_extraction",
                $"Parts larger than {LimitWarnings.Number(ceiling)} bytes were not read; the document would not fit in memory", part);
        else
            LimitWarnings.NoteItem("max_archive_size", "archive_extraction",
                $"The file unpacks to more than {LimitWarnings.Number(_maxBytes)} bytes (max_archive_size); these parts were not read or cut short", part);
        return SecurityException.PartTooLarge(part, Math.Min(ceiling, _maxBytes));
    }

    /// <summary>One file in the package.</summary>
    internal sealed class ZipPart(ZipPackage package, ZipArchiveEntry entry)
    {
        /// <summary>Bytes of this part counted already. Reading a part again costs nothing new.</summary>
        private long _counted;

        public string FullName => entry.FullName;

        /// <summary>The name without its folder.</summary>
        public string Name => entry.Name;

        /// <summary>The unpacked size, as the directory declares it.</summary>
        public long Length => entry.Length;

        /// <summary>Open the part for reading piece by piece.</summary>
        /// <exception cref="SecurityException">
        /// The part is over a limit. A read from the stream throws it too.
        /// </exception>
        public Stream Open() => Open(package._maxBytes);

        /// <summary>Open a part that will be held in memory whole.</summary>
        public Stream OpenWhole() => Open(Math.Min(package._maxTree, package._maxBytes));

        private Stream Open(long ceiling)
        {
            package.Admit(entry, ceiling);
            return new CountingStream(this, entry.Open(), ceiling);
        }

        /// <summary>The whole part. Throws as <see cref="Open()"/> does.</summary>
        public byte[] ReadAll()
        {
            using var source = OpenWhole();
            return ArchiveBudget.ReadToEnd(source, entry.Length, entry.CompressedLength);
        }

        /// <summary>The whole part, or null when it is over a limit, which a warning then says.</summary>
        public byte[]? TryReadAll()
        {
            try { return ReadAll(); }
            catch (SecurityException) { return null; }
        }

        /// <summary>The whole part as text: by its byte order mark, else as UTF-8.</summary>
        public string ReadText()
        {
            using var source = OpenWhole();
            using var reader = new StreamReader(source);
            return Cancel.ReadToEnd(reader);
        }

        /// <summary><see cref="ReadText"/>, or null when the part is over a limit.</summary>
        public string? TryReadText()
        {
            try { return ReadText(); }
            catch (SecurityException) { return null; }
        }

        private void Count(long position, long ceiling)
        {
            if (position > ceiling) throw package.OverCeiling(FullName, ceiling);
            if (position <= _counted) return;
            package._unpacked += position - _counted;
            _counted = position;
            if (package._unpacked > package._maxBytes) throw package.OverCeiling(FullName, package._maxBytes);
        }

        private sealed class CountingStream(ZipPart part, Stream inner, long ceiling) : Stream
        {
            private long _position;

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                Cancel.ThrowIfRequested();
                int read = inner.Read(buffer);
                _position += read;
                part.Count(_position, ceiling);
                return read;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
