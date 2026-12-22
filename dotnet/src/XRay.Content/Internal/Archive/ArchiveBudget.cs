using XRay.Content.Core;

namespace XRay.Content.Internal.Archive;

/// <summary>
/// What one archive extraction may decompress and may put out, shared by every nesting level: the
/// outermost archive creates it from its limits and each nested one charges the same counters, so nesting
/// cannot multiply <see cref="SecurityLimits.MaxArchiveSize"/>. Port of <c>ArchiveBudget</c>
/// (<c>extractors/security.rs</c>).
/// </summary>
internal sealed class ArchiveBudget(SecurityLimits limits)
{
    private long _childOutput;

    /// <summary>The bytes the rest of the extraction may still decompress.</summary>
    public long Remaining { get; private set; } = limits.MaxArchiveSize;

    public SecurityLimits Limits { get; } = limits;

    /// <summary>Charges decompressed bytes, before they are read when the size is declared.</summary>
    public void Charge(ulong bytes, string member)
    {
        if (bytes > (ulong)Math.Max(Remaining, 0))
            throw new ValidationException(
                $"Archive member '{member}' exceeds max_archive_size ({bytes} additional bytes, {Remaining} available)");
        Remaining -= (long)bytes;
    }

    /// <summary>Copies a member, charging what it really decompresses to.</summary>
    public byte[] Read(Stream member, string name)
    {
        using var output = new MemoryStream();
        long available = Remaining;
        bool complete = false;
        try
        {
            complete = Cancel.CopyBounded(member, output, available);
        }
        finally
        {
            // A read that fails or is cut short has spent what it wrote.
            Remaining -= Math.Min(output.Length, available);
        }
        if (!complete)
            throw new ValidationException(
                $"Archive member '{name}' exceeds max_archive_size while reading ({available} bytes available)");
        return output.ToArray();
    }

    /// <summary>Charges the text a nested document produced; null, or why it does not fit.</summary>
    public string? ChargeOutput(string text)
    {
        long size = _childOutput + System.Text.Encoding.UTF8.GetByteCount(text);
        if (size > Limits.MaxContentSize) return SecurityException.ContentTooLarge(size, Limits.MaxContentSize).Message;
        _childOutput = size;
        return null;
    }
}
