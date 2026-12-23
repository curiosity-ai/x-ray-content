using XRay.Content.Core;
using XRay.Content.Internal.Email;

namespace XRay.Content.Internal.Web;

/// <summary>A file of a saved page. Its bytes are decoded when asked for.</summary>
internal sealed class WebPart(string type, string? charset, Uri address, string? named, string? id, Func<byte[]> bytes)
{
    private byte[]? _bytes;

    /// <summary>The media type in lower case, without parameters.</summary>
    public string Type { get; } = type;
    public string? Charset { get; } = charset;
    /// <summary>Where the file was, made absolute; see <see cref="Named"/>.</summary>
    public Uri Address { get; } = address;
    /// <summary>The address as the archive has it, or null when it has none.</summary>
    public string? Named { get; } = named;
    public string? Id { get; } = id;
    public byte[] Bytes => _bytes ??= bytes();

    public bool IsHtml => Type is "text/html" or "application/xhtml+xml";
    public bool IsImage => Type.StartsWith("image/", StringComparison.Ordinal);

    /// <summary>The page as text. The archive names the charset of what it holds; the page itself may be wrong about it by now.</summary>
    public string Html()
    {
        byte[] content = Bytes;
        if (Charset is null || CharsetDecoder.IsAsciiLabel(Charset)) return SourceText.DecodeHtml(content).Text;
        return SourceText.StripBom(CharsetDecoder.Decode(Charset, content));
    }

    public string Text() => SourceText.StripBom(CharsetDecoder.Decode(Charset, Bytes));
}
