using System.Text.Json.Serialization;

namespace XRay.Content.Core;

/// <summary>
/// Limits applied to hostile input during extraction, ported from Rust
/// <c>extractors/security.rs</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every value here is high enough that no legitimate document in the corpus comes near it, and low
/// enough that a document engineered to exhaust memory or CPU is stopped before it does. The defaults
/// are upstream's, except <see cref="MaxTableCells"/>, <see cref="MaxArchiveSize"/> and
/// <see cref="MaxFilesInArchive"/>, which are higher.
/// </para>
/// <para>
/// The limits on amount (<see cref="MaxContentSize"/>, <see cref="MaxIterations"/>,
/// <see cref="MaxTableCells"/> and the three archive limits) do not fail a document: extraction keeps
/// what was read up to the limit and adds a <see cref="Types.ProcessingWarning"/> that names it.
/// Upstream refuses the document instead. The limits on nesting, on one token
/// (<see cref="MaxEntityLength"/>) and on pages (<see cref="MaxPages"/>) do refuse it.
/// </para>
/// </remarks>
public sealed class SecurityLimits
{
    /// <summary>
    /// Maximum bytes unpacked from one archive (2 GiB), counting archives nested in it, or from one
    /// file that is a ZIP inside: Office, OpenDocument, EPUB, HWPX, iWork.
    /// </summary>
    /// <remarks>
    /// Counted on the bytes that come out of the decompressor, not on what the directory declares.
    /// Archive entries past it are left out with a warning. An Office file loses the parts past it the
    /// same way, except the part that holds its body: without that there is no document, so it is refused.
    /// </remarks>
    [JsonPropertyName("max_archive_size")]
    public long MaxArchiveSize { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Maximum compression ratio of one archive entry (100:1).</summary>
    /// <remarks>
    /// An entry over it is skipped with a warning naming it; the others are extracted. It applies to
    /// entries of 32 MiB and more. Parts of Office files compress far better than ordinary files, so
    /// they are allowed five times this ratio, and any ratio up to 256 MiB.
    /// </remarks>
    [JsonPropertyName("max_compression_ratio")]
    public long MaxCompressionRatio { get; set; } = 100;

    /// <summary>
    /// Maximum number of entries read from an archive (100,000), counting archives nested in it. The
    /// rest are left out with a warning.
    /// </summary>
    [JsonPropertyName("max_files_in_archive")]
    public long MaxFilesInArchive { get; set; } = 100_000;

    /// <summary>Maximum nesting depth for non-XML structures (protobuf, JSON).</summary>
    [JsonPropertyName("max_nesting_depth")]
    public long MaxNestingDepth { get; set; } = 1024;

    /// <summary>
    /// Maximum length of any single entity, attribute value or token (1 MiB). A per-token cap,
    /// not a total: a billion-laughs expansion where one entity becomes hundreds of megabytes is
    /// caught here, while a genuinely long paragraph or CDATA block is left to
    /// <see cref="MaxContentSize"/>.
    /// </summary>
    [JsonPropertyName("max_entity_length")]
    public long MaxEntityLength { get; set; } = 1024 * 1024;

    /// <summary>
    /// Maximum total text accumulated for one document (100 MiB, as UTF-8). Text past it is left out
    /// with a warning.
    /// </summary>
    [JsonPropertyName("max_content_size")]
    public long MaxContentSize { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Maximum parser-loop turns for one document (10,000,000). Reading stops there with a warning.
    /// </summary>
    [JsonPropertyName("max_iterations")]
    public long MaxIterations { get; set; } = 10_000_000;

    /// <summary>Maximum XML element nesting depth.</summary>
    [JsonPropertyName("max_xml_depth")]
    public long MaxXmlDepth { get; set; } = 1024;

    /// <summary>
    /// Maximum table cells kept from one document (1,000,000). Only cells that hold something
    /// count.
    /// </summary>
    /// <remarks>
    /// Extraction keeps the cells in reading order —
    /// row by row, sheet by sheet, table by table — until the limit, stops there, and adds a
    /// <see cref="Types.ProcessingWarning"/> naming the limit, how many cells were kept and what was
    /// cut short or left out. A document over it never fails. Upstream's default is 100,000, which
    /// ordinary workbooks pass.
    /// </remarks>
    [JsonPropertyName("max_table_cells")]
    public long MaxTableCells { get; set; } = 1_000_000;

    /// <summary>
    /// Maximum number of pages in a single document. <c>null</c> means unlimited.
    /// </summary>
    /// <remarks>
    /// Checked once the page count is known and before any per-page work starts. Byte-size limits
    /// do not bound page count: a scanned page can compress to a few kilobytes, so a document well
    /// under <see cref="MaxContentSize"/> or <see cref="MaxArchiveSize"/> can still hold thousands
    /// of pages of per-page work. Defaults to unlimited because a real ceiling here is
    /// workload-specific and a low default would silently reject legitimate large documents;
    /// callers that want a ceiling set this explicitly. Upstream GH#1451, GH#764.
    /// </remarks>
    [JsonPropertyName("max_pages")]
    public long? MaxPages { get; set; }

    /// <summary>
    /// Maximum approximate count of markup tags in HTML input: every <c>&lt;</c> followed by a letter,
    /// <c>!</c>, <c>?</c> or <c>/</c>, counted before anything is parsed. The documents of one EPUB share it; an
    /// e-mail body over it is read as text.
    /// </summary>
    [JsonPropertyName("max_html_elements")]
    public long MaxHtmlElements { get; set; } = 1_000_000;
}

/// <summary>Which limit a <see cref="SecurityException"/> reports.</summary>
public enum SecurityViolation
{
    ZipBombDetected,
    ArchiveTooLarge,
    TooManyFiles,
    NestingTooDeep,
    ContentTooLarge,
    EntityTooLong,
    TooManyIterations,
    XmlDepthExceeded,
    TooManyCells,
    TooManyPages,
    UnreadableEntry,
    TooManyHtmlElements,
}

/// <summary>
/// A security limit was exceeded. Upstream returns <c>SecurityError</c>, which
/// <c>From&lt;SecurityError&gt; for XbergError</c> turns into <c>XbergError::Security</c>;
/// here the same information travels as an exception, and
/// <see cref="Extractor"/> maps it to the <c>security</c> / 1006 error item upstream emits.
/// </summary>
public sealed class SecurityException : Exception
{
    public SecurityViolation Violation { get; }

    private SecurityException(SecurityViolation violation, string message) : base(message) =>
        Violation = violation;

    // Message text matches Rust's `Display for SecurityError` so a caller comparing strings
    // across the two implementations sees the same thing.
    internal static SecurityException ZipBomb(ulong compressed, ulong uncompressed, double ratio) =>
        new(SecurityViolation.ZipBombDetected,
            $"Potential ZIP bomb detected: compressed {compressed}B -> uncompressed {uncompressed}B "
            + $"(ratio: {ratio.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}:1)");

    internal static SecurityException ArchiveTooLarge(ulong size, long max) =>
        new(SecurityViolation.ArchiveTooLarge, $"Archive too large: {size} bytes (max: {max} bytes)");

    internal static SecurityException PartTooLarge(string part, long max) =>
        new(SecurityViolation.ArchiveTooLarge,
            $"The part '{part}', which the document cannot be read without, unpacks to more than {max} bytes");

    internal static SecurityException TooManyFiles(long count, long max) =>
        new(SecurityViolation.TooManyFiles, $"Archive has too many files: {count} (max: {max})");

    internal static SecurityException NestingTooDeep(long depth, long max) =>
        new(SecurityViolation.NestingTooDeep, $"Nesting too deep: {depth} levels (max: {max})");

    internal static SecurityException ContentTooLarge(long size, long max) =>
        new(SecurityViolation.ContentTooLarge, $"Content too large: {size} bytes (max: {max} bytes)");

    internal static SecurityException EntityTooLong(long length, long max) =>
        new(SecurityViolation.EntityTooLong, $"Entity too long: {length} chars (max: {max})");

    internal static SecurityException TooManyIterations(long count, long max) =>
        new(SecurityViolation.TooManyIterations, $"Too many iterations: {count} (max: {max})");

    internal static SecurityException XmlDepthExceeded(long depth, long max) =>
        new(SecurityViolation.XmlDepthExceeded, $"XML depth exceeded: {depth} (max: {max})");

    internal static SecurityException TooManyCells(long cells, long max) =>
        new(SecurityViolation.TooManyCells, $"Too many table cells: {cells} (max: {max})");

    internal static SecurityException TooManyPages(long count, long max) =>
        new(SecurityViolation.TooManyPages,
            $"Document has too many pages: {count} (max: {max}). Raise `security_limits.max_pages` "
            + "if this document is legitimate, or split it before extraction.");

    internal static SecurityException TooManyHtmlElements(long count, long max) =>
        new(SecurityViolation.TooManyHtmlElements,
            $"HTML document has too many elements: {count} (max: {max}). Raise "
            + "`security_limits.max_html_elements` if this document is legitimate.");

    internal static SecurityException UnreadableEntry(int index, string reason) =>
        new(SecurityViolation.UnreadableEntry,
            $"Archive entry {index} could not be read for security accounting: {reason}");
}

/// <summary>
/// The running counters for one document's extraction: nesting depth, loop turns, accumulated
/// text, per-token length, and table cells. One instance threaded into a parser enforces every
/// limit <see cref="SecurityLimits"/> advertises.
/// </summary>
/// <remarks>
/// <see cref="Step"/>, <see cref="AccountText"/> and <see cref="AddCells"/> throw past their limit.
/// This library's own extractors keep what they have instead and use the counters beside them:
/// <see cref="Continue"/>, <see cref="Fit"/> and <see cref="Cells"/>.
///
/// Every counter accumulates with saturating arithmetic. The numbers being added come from
/// attacker-controlled headers and can each sit near the top of the range, so an unchecked add
/// would wrap a running total back down to something small and let the document through.
/// </remarks>
public sealed class SecurityBudget
{
    private readonly long _maxDepth;
    private readonly long _maxIterations;
    private readonly long _maxEntityLength;
    private readonly long _maxContentSize;
    private readonly long _maxTableCells;

    private long _depth;
    private long _iterations;
    private long _contentSize;
    private long _cells;

    public SecurityBudget(SecurityLimits limits)
    {
        Limits = limits;
        // Both knobs bound the same parse, so the budget honours the tighter of the two. Taking
        // the looser one would silently discard a caller's attempt to clamp nesting via either.
        _maxDepth = Math.Min(limits.MaxXmlDepth, limits.MaxNestingDepth);
        _maxIterations = limits.MaxIterations;
        _maxEntityLength = limits.MaxEntityLength;
        _maxContentSize = limits.MaxContentSize;
        _maxTableCells = limits.MaxTableCells;
        Cells = new Internal.Tables.CellAllowance(limits.MaxTableCells);
    }

    /// <summary>
    /// The table cells this document may still keep. Extractors charge cells here, where reaching
    /// the limit truncates; <see cref="AddCells"/> is the counter that refuses.
    /// </summary>
    internal Internal.Tables.CellAllowance Cells { get; }

    /// <summary>The limits this budget was made with.</summary>
    internal SecurityLimits Limits { get; }

    /// <summary>The budget a config asks for, or the defaults when it names none.</summary>
    public static SecurityBudget FromConfig(ExtractionConfig config) =>
        new(config.SecurityLimits ?? new SecurityLimits());

    /// <summary>A budget at the default limits, for call sites with no config to inherit from.</summary>
    public static SecurityBudget Default() => new(new SecurityLimits());

    /// <summary>
    /// A budget for iWork's protobuf containers, which have no XML depth to speak of, so the
    /// format-agnostic nesting limit is the one that applies.
    /// </summary>
    public static SecurityBudget ForIWork(SecurityLimits limits)
    {
        var l = new SecurityLimits
        {
            MaxArchiveSize = limits.MaxArchiveSize,
            MaxCompressionRatio = limits.MaxCompressionRatio,
            MaxFilesInArchive = limits.MaxFilesInArchive,
            MaxNestingDepth = limits.MaxNestingDepth,
            MaxEntityLength = limits.MaxEntityLength,
            MaxContentSize = limits.MaxContentSize,
            MaxIterations = limits.MaxIterations,
            MaxXmlDepth = limits.MaxNestingDepth,
            MaxTableCells = limits.MaxTableCells,
            MaxPages = limits.MaxPages,
            MaxHtmlElements = limits.MaxHtmlElements,
        };
        return new SecurityBudget(l);
    }

    /// <summary>One parser-loop turn. Call before reading each event.</summary>
    public void Step()
    {
        _iterations = SaturatingAdd(_iterations, 1);
        // Every parser that charges its loop turns to a budget — CSV, XML, JSON, iWork — notices a
        // cancellation here without a check of its own.
        Cancel.Every(_iterations, 0xFF);
        if (_iterations > _maxIterations)
            throw SecurityException.TooManyIterations(_iterations, _maxIterations);
    }

    /// <summary>Enter one level of nesting, on a start event.</summary>
    public void Enter()
    {
        _depth = SaturatingAdd(_depth, 1);
        if (_depth > _maxDepth)
            throw SecurityException.NestingTooDeep(_depth, _maxDepth);
    }

    /// <summary>Leave one level of nesting. Saturates at zero, so an unbalanced close event in a
    /// malformed document cannot drive the counter negative.</summary>
    public void Leave()
    {
        if (_depth > 0) _depth--;
    }

    /// <summary>Account for <paramref name="length"/> more bytes of emitted text.</summary>
    public void AccountText(long length)
    {
        _contentSize = SaturatingAdd(_contentSize, length);
        if (_contentSize > _maxContentSize)
            throw SecurityException.ContentTooLarge(_contentSize, _maxContentSize);
    }

    /// <summary>Check one entity or token against the per-token cap.</summary>
    public void CheckEntity(string value)
    {
        // Upstream measures `str::len()`, which is UTF-8 bytes; a .NET string's Length is UTF-16
        // code units, and the two disagree on any non-ASCII input.
        long length = System.Text.Encoding.UTF8.GetByteCount(value);
        if (length > _maxEntityLength)
            throw SecurityException.EntityTooLong(length, _maxEntityLength);
    }

    /// <summary>Check one attribute. The name is taken for the call shape upstream uses; the cap
    /// applies to the value, attribute names being short by construction.</summary>
    public void CheckAttr(string name, string value) => CheckEntity(value);

    /// <summary>
    /// Account for <paramref name="count"/> more table cells, refusing past
    /// <see cref="SecurityLimits.MaxTableCells"/>. This library's own extractors truncate at that
    /// limit instead and do not call it.
    /// </summary>
    public void AddCells(long count)
    {
        _cells = SaturatingAdd(_cells, count);
        if (_cells > _maxTableCells)
            throw SecurityException.TooManyCells(_cells, _maxTableCells);
    }

    /// <summary>
    /// Whether the text or step limit has been reached. Everything after that point is left out, so
    /// that what is kept is the start of the document and not a selection from it.
    /// </summary>
    internal bool Stopped { get; private set; }

    /// <summary>Whether it was the text limit that did it.</summary>
    internal bool RanOutOfText { get; private set; }

    /// <summary>
    /// One parser-loop turn, false when the parser has to stop: the step limit is reached, which is
    /// recorded as a warning, or <see cref="Fit"/> already ran out of text.
    /// </summary>
    internal bool Continue()
    {
        if (Stopped) return false;
        if (TryStep()) return true;
        StopSteps();
        return false;
    }

    /// <summary>
    /// Charge <paramref name="text"/> and return as much of it as the text limit still allows: all of
    /// it, its start, or nothing. Cutting is recorded as a warning.
    /// </summary>
    internal string Fit(string text)
    {
        if (Stopped) return "";
        long length = System.Text.Encoding.UTF8.GetByteCount(text);
        long left = _maxContentSize - _contentSize;
        if (length <= left)
        {
            _contentSize += length;
            return text;
        }
        StopText();
        return Utf8Prefix(text, left);
    }

    /// <summary>
    /// <see cref="Fit"/> for a loop: false when nothing of the text may be added and the loop is over.
    /// </summary>
    internal bool TryFit(string text, out string kept)
    {
        kept = Fit(text);
        return kept.Length > 0 || !Stopped;
    }

    /// <summary>
    /// The part of an input that is itself text which the text limit allows, for the formats whose
    /// output cannot be longer than their input.
    /// </summary>
    internal ReadOnlySpan<byte> FitInput(ReadOnlySpan<byte> content)
    {
        long left = Math.Max(0, _maxContentSize - _contentSize);
        if (content.Length <= left)
        {
            _contentSize += content.Length;
            return content;
        }
        StopText();
        int end = (int)left;
        // Nor inside a UTF-16 unit, for a file whose byte order mark says it is that.
        if (content[0] is 0xFF or 0xFE) return content[..(end & ~1)];
        // Not between the bytes of one character. No UTF-8 character has more than three of these.
        for (int back = 0; back < 3 && end > 0 && (content[end] & 0xC0) == 0x80; back++) end--;
        return content[..end];
    }

    /// <summary>
    /// Run a walk that charges this budget with the counters that throw. When one of them reaches its
    /// limit, what the walk has built stands and a warning is recorded. False when that happened.
    /// Nesting and an overlong token are no limits of amount and still throw.
    /// </summary>
    internal bool Keep(Action walk)
    {
        try
        {
            walk();
            return !Stopped;
        }
        catch (SecurityException e) when (e.Violation is SecurityViolation.TooManyIterations
            or SecurityViolation.ContentTooLarge or SecurityViolation.TooManyCells)
        {
            if (e.Violation == SecurityViolation.TooManyIterations) StopSteps();
            else if (e.Violation == SecurityViolation.ContentTooLarge) StopText();
            else
            {
                Stopped = true;
                LimitWarnings.Note("max_table_cells", "security_limits",
                    $"Extraction stopped at the limit of {LimitWarnings.Number(_maxTableCells)} table cells "
                    + "(max_table_cells); what was read up to there was kept. Raise the limit to extract the rest.");
            }
            return false;
        }
    }

    private void StopSteps()
    {
        Stopped = true;
        LimitWarnings.Note("max_iterations", "security_limits",
            $"Extraction stopped at the limit of {LimitWarnings.Number(_maxIterations)} processing steps "
            + "(max_iterations); what was read up to there was kept. Raise the limit to extract the rest.");
    }

    private void StopText()
    {
        Stopped = RanOutOfText = true;
        LimitWarnings.Note("max_content_size", "security_limits",
            $"Extraction stopped at the limit of {LimitWarnings.Number(_maxContentSize)} bytes of text "
            + "(max_content_size); the text up to there was kept. Raise the limit to extract the rest.");
    }

    /// <summary>The longest start of <paramref name="text"/> that is no more than so many bytes of UTF-8.</summary>
    internal static string Utf8Prefix(string text, long maxBytes)
    {
        long bytes = 0;
        int end = 0;
        while (end < text.Length)
        {
            // An unpaired surrogate decodes as U+FFFD, three bytes, which is what it encodes to.
            System.Text.Rune.DecodeFromUtf16(text.AsSpan(end), out var rune, out int consumed);
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes) break;
            end += consumed;
        }
        return text[..end];
    }

    /// <summary>
    /// <see cref="Step"/> that reports rather than throws.
    /// </summary>
    /// <remarks>
    /// It leaves saying so to the caller; <see cref="Continue"/> records the warning as well.
    /// </remarks>
    public bool TryStep()
    {
        try { Step(); return true; }
        catch (SecurityException) { return false; }
    }

    /// <summary><see cref="AccountText"/> that reports rather than throws.</summary>
    public bool TryAccountText(long length)
    {
        try { AccountText(length); return true; }
        catch (SecurityException) { return false; }
    }

    /// <summary><see cref="AddCells"/> that reports rather than throws.</summary>
    public bool TryAddCells(long count)
    {
        try { AddCells(count); return true; }
        catch (SecurityException) { return false; }
    }

    /// <summary>Table cells that can still be charged.</summary>
    internal long RemainingTableCells => Math.Max(_maxTableCells - _cells, 0);

    /// <summary>Give back cells that were charged and turned out not to exist.</summary>
    internal void ReleaseTableCells(long count) => _cells = Math.Max(_cells - count, 0);

    /// <summary>The table-cell and text charges, which a part that is left out gives back.</summary>
    internal readonly record struct Charges(long Cells, long Text);

    internal Charges CurrentCharges => new(_cells, _contentSize);

    internal void Restore(Charges charges) => (_cells, _contentSize) = (charges.Cells, charges.Text);

    private static long SaturatingAdd(long a, long b)
    {
        long sum = unchecked(a + b);
        // Overflow iff the operands share a sign that the result does not.
        if (((a ^ sum) & (b ^ sum)) < 0) return long.MaxValue;
        return sum;
    }
}

/// <summary>
/// Document-level checks that do not belong to any one parser.
/// </summary>
public static class DocumentLimits
{
    /// <summary>
    /// Reject a document whose page (or slide, or frame) count exceeds
    /// <see cref="SecurityLimits.MaxPages"/>.
    /// </summary>
    /// <remarks>
    /// Rejects rather than truncates, matching every other primary-document limit. Call this once
    /// the count is known and before any per-page work begins; it short-circuits entirely when the
    /// limit is unset, which is the default. Upstream GH#1451.
    /// </remarks>
    public static void EnforcePageCount(long count, SecurityLimits? limits)
    {
        if (limits?.MaxPages is not { } max) return;
        if (count > max) throw SecurityException.TooManyPages(count, max);
    }
}

/// <summary>
/// Archive-level checks, applied to a zip central directory before anything is decompressed.
/// </summary>
/// <remarks>
/// They refuse the whole archive on what its directory declares. This library's own extractors do not
/// use them: they skip what is over a limit, counting the bytes that are really unpacked. See
/// <see cref="Internal.Archive.ZipPackage"/> and <see cref="Internal.Archive.ArchiveBudget"/>.
/// </remarks>
public static class ZipBombValidator
{
    /// <summary>
    /// Validate a zip archive's declared sizes.
    /// </summary>
    /// <remarks>
    /// Every entry in the central directory is accounted for, from the header alone — no
    /// decompressor is built — so an entry using an unsupported method or needing a password
    /// still contributes to the totals instead of dropping out of them. An entry whose header
    /// cannot be read is reported rather than skipped: an unaccounted entry means the aggregate
    /// totals no longer bound what extraction will do.
    /// </remarks>
    /// <summary>
    /// Open a zip and validate it before anything is read out of it. The archive is disposed if
    /// validation fails, so a caller's <c>using</c> is not what stands between a rejected bomb and
    /// a leaked handle.
    /// </summary>
    public static System.IO.Compression.ZipArchive OpenValidated(Stream stream, SecurityLimits? limits)
    {
        var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);
        try
        {
            Validate(archive, limits ?? new SecurityLimits());
        }
        catch (Exception) when (Cancel.NotCancelling)
        {
            archive.Dispose();
            throw;
        }
        return archive;
    }

    /// <summary>
    /// Smallest uncompressed size, of one member or of the whole archive, the ratio cap applies to.
    /// </summary>
    /// <remarks>
    /// The ratio cap guards against one member that inflates to hundreds of megabytes. Below
    /// this size the ratio says nothing about memory use, and real documents exceed 100:1 there:
    /// blank-page JPEGs, empty stylesheets and whitespace-padded pages (upstream GH#1496), and the
    /// EMF/WMF drawings Office embeds for charts, which reach several MiB at 100-300:1 (GH#3416).
    /// The total-size cap still bounds the aggregate.
    /// </remarks>
    internal const long RatioFloor = 32 * 1024 * 1024;

    public static void Validate(System.IO.Compression.ZipArchive archive, SecurityLimits limits)
    {
        var entries = archive.Entries;
        if (entries.Count > limits.MaxFilesInArchive)
            throw SecurityException.TooManyFiles(entries.Count, limits.MaxFilesInArchive);

        ulong maxArchiveSize = (ulong)limits.MaxArchiveSize;
        double maxRatio = limits.MaxCompressionRatio;
        ulong totalUncompressed = 0;
        ulong totalCompressed = 0;

        for (int index = 0; index < entries.Count; index++)
        {
            ulong compressed, uncompressed;
            try
            {
                compressed = (ulong)entries[index].CompressedLength;
                uncompressed = (ulong)entries[index].Length;
            }
            catch (Exception e) when (Cancel.NotCancelling)
            {
                throw SecurityException.UnreadableEntry(index, e.Message);
            }

            totalUncompressed = SaturatingAdd(totalUncompressed, uncompressed);
            totalCompressed = SaturatingAdd(totalCompressed, compressed);

            if (uncompressed > 0 && (compressed == 0 || uncompressed >= (ulong)RatioFloor))
            {
                // A zero compressed size against a non-zero uncompressed one is not something any
                // compressor produces; calling the ratio infinite stops the entry slipping past
                // this check on a division that never happens.
                double ratio = compressed == 0 ? double.PositiveInfinity : (double)uncompressed / compressed;
                if (ratio > maxRatio)
                    throw SecurityException.ZipBomb(compressed, uncompressed, ratio);
            }

            if (totalUncompressed > maxArchiveSize)
                throw SecurityException.ArchiveTooLarge(totalUncompressed, limits.MaxArchiveSize);
        }

        if (totalCompressed > 0 && totalUncompressed >= (ulong)RatioFloor)
        {
            double ratio = (double)totalUncompressed / totalCompressed;
            if (ratio > maxRatio)
                throw SecurityException.ZipBomb(totalCompressed, totalUncompressed, ratio);
        }
    }

    /// <summary>
    /// Read an entry, stopping at <paramref name="maxBytes"/> whatever size its header declares.
    /// </summary>
    internal static byte[] ReadBounded(System.IO.Compression.ZipArchiveEntry entry, long maxBytes)
    {
        using var source = entry.Open();
        using var buffer = new MemoryStream();
        if (!Cancel.CopyBounded(source, buffer, maxBytes))
            throw SecurityException.ArchiveTooLarge((ulong)Math.Max(entry.Length, maxBytes + 1), maxBytes);
        return buffer.ToArray();
    }

    private static ulong SaturatingAdd(ulong a, ulong b)
    {
        ulong sum = unchecked(a + b);
        return sum < a ? ulong.MaxValue : sum;
    }
}

/// <summary>XML parsing held to the element depth a document may have.</summary>
internal static class XmlLimits
{
    /// <summary>
    /// <see cref="Cancel.ParseXml"/>, refusing a document whose elements nest deeper than
    /// <see cref="SecurityLimits.MaxXmlDepth"/> or <see cref="SecurityLimits.MaxNestingDepth"/>. Code
    /// that recurses over the result is bounded by the same number.
    /// </summary>
    public static System.Xml.Linq.XDocument Parse(string xml, System.Xml.Linq.LoadOptions options, SecurityLimits? limits)
    {
        limits ??= new SecurityLimits();
        long maxDepth = Math.Min(limits.MaxXmlDepth, limits.MaxNestingDepth);
        var document = Cancel.ParseXml(xml, options);
        long depth = 1;
        var element = document.Root;
        for (long visited = 0; element is not null; visited++)
        {
            Cancel.Every(visited, 0xFFFF);
            if (depth > maxDepth) throw SecurityException.XmlDepthExceeded(depth, maxDepth);
            if (element.Elements().FirstOrDefault() is { } child) { element = child; depth++; continue; }
            System.Xml.Linq.XElement? next = null;
            while (element is not null && (next = NextElement(element)) is null) { element = element.Parent; depth--; }
            element = next;
        }
        return document;
    }

    private static System.Xml.Linq.XElement? NextElement(System.Xml.Linq.XElement element)
    {
        for (var node = element.NextNode; node is not null; node = node.NextNode)
            if (node is System.Xml.Linq.XElement next) return next;
        return null;
    }
}

/// <summary>Path-safety predicate shared by the archive and container extractors.</summary>
public static class PathSafety
{
    /// <summary>
    /// Whether <paramref name="path"/> contains a parent-directory component.
    /// </summary>
    /// <remarks>
    /// Split into components rather than searched as a string, so a normalised `a/../b` is caught
    /// while a benign `1..2` — a list-numbering prefix, say — is not.
    /// </remarks>
    public static bool HasPathTraversal(string path)
    {
        foreach (var part in path.Split('/', '\\'))
            if (part == "..") return true;
        return false;
    }

    /// <summary>
    /// The archive entry a part's relationship names: <paramref name="target"/> resolved against the
    /// folder <paramref name="baseFolder"/>, or from the archive root when it starts with a slash.
    /// <c>null</c> when it leaves the archive or is not a path. Port of <c>resolve_container_entry</c>.
    /// </summary>
    internal static string? ResolveContainerEntry(string baseFolder, string target)
    {
        target = target.Replace('\\', '/');
        if (target.Contains('\0') || target.StartsWith("//", StringComparison.Ordinal)
            || (target.Length >= 2 && char.IsAsciiLetter(target[0]) && target[1] == ':')) return null;

        var parts = new List<string>();
        foreach (var part in (target.StartsWith('/') ? target : baseFolder + "/" + target).Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }
        return parts.Count == 0 ? null : string.Join('/', parts);
    }
}

/// <summary>
/// Input failed a structural precondition. Mirrors upstream's <c>XbergError::Validation</c>,
/// which is what the archive and HWPX extractors turn a security failure into rather than
/// letting it surface as <c>XbergError::Security</c> — the two produce different error items and
/// the difference is upstream's, not this port's.
/// </summary>
public sealed class ValidationException : Exception
{
    public ValidationException(string message) : base(message) { }
}

/// <summary>
/// Charging rules for tabular input that refuse past <see cref="SecurityLimits.MaxTableCells"/>.
/// The library's own spreadsheet extractors truncate at that limit instead and do not use it.
/// </summary>
public static class TableBudget
{
    /// <summary>
    /// Charge a workbook's cells and cell text against <paramref name="budget"/>.
    /// </summary>
    /// <remarks>
    /// A sheet's extent is declared, not counted: a workbook can claim a billion cells in a few
    /// hundred bytes. The charge is rows times the widest row for that reason — the shape the
    /// consumer will have to materialise, not the cells the file bothered to write down.
    /// </remarks>
    public static void ChargeSheets(SecurityBudget budget, IEnumerable<List<List<string>>?> sheets)
    {
        foreach (var cells in sheets)
        {
            if (cells is null) continue;
            long rowCount = cells.Count;
            long colCount = 0;
            foreach (var row in cells) colCount = Math.Max(colCount, row.Count);
            budget.AddCells(SaturatingMul(rowCount, colCount));
            foreach (var row in cells)
                foreach (var cell in row)
                    budget.AccountText(System.Text.Encoding.UTF8.GetByteCount(cell));
        }
    }

    private static long SaturatingMul(long a, long b)
    {
        if (a == 0 || b == 0) return 0;
        long product = unchecked(a * b);
        if (product / b != a) return long.MaxValue;
        return product;
    }
}
