namespace XRay.Content.Internal.Imaging;

/// <summary>The short name of an image format, by the first bytes. Ports <c>extraction/image_format.rs</c>.</summary>
internal static class ImageFormats
{
    public const string Unknown = "unknown";

    public static string Detect(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith<byte>([0xFF, 0xD8, 0xFF])) return "jpeg";
        if (data.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47])) return "png";
        if (data.StartsWith("GIF"u8)) return "gif";
        if (data.StartsWith("BM"u8)) return "bmp";
        if (data.StartsWith("<svg"u8) || data.StartsWith("<?xml"u8)) return "svg";
        if (data.StartsWith("II\x2A\0"u8) || data.StartsWith("MM\0\x2A"u8)) return "tiff";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return "webp";
        if (data.StartsWith<byte>([0xD7, 0xCD, 0xC6, 0x9A])
            || (data.Length >= 18 && data[0] is 1 or 2 && data[1..5].SequenceEqual<byte>([0, 9, 0, 0]) && data[5] is 1 or 3)) return "wmf";
        if (data.Length >= 44 && data.StartsWith<byte>([1, 0, 0, 0]) && data[40..44].SequenceEqual(" EMF"u8)) return "emf";
        return Unknown;
    }
}
