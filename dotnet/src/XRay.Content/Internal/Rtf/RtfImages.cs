// Ported from crates/xberg/src/extractors/rtf/images.rs
// Image metadata and binary data extraction from `\pict` groups.

using System.Text;
using XRay.Content.Core;

namespace XRay.Content.Internal.Rtf;

/// <summary>Parsed image data from a `\pict` group.</summary>
internal sealed class RtfImage
{
    public string Format { get; set; } = "jpeg";
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

internal static class RtfImages
{
    /// <summary>
    /// Reads the picture of a `\pict` group up to the group's closing brace, or null when its data is missing or not
    /// hexadecimal. Mirrors Rust `extract_pict_image`.
    /// </summary>
    /// <remarks>
    /// Only digits of the group itself are picture data: a nested group holds properties and identifiers
    /// (`\picprop`, `\blipuid`), some of them in hexadecimal too. A `\bin` payload was turned into digits before the
    /// document was decoded; one that is still here is cut short and is passed over.
    /// </remarks>
    public static RtfImage? ReadPicture(CharCursor chars)
    {
        string format = "jpeg"; // default
        int depth = 0;
        var hex = new StringBuilder();

        int ch;
        for (int tick = 0; (ch = chars.Peek()) >= 0; tick++)
        {
            Cancel.Every(tick, 0xFFFF);
            if (ch == '}' && depth == 0) break;
            chars.Next();

            if (ch == '{') depth++;
            else if (ch == '}') depth--;
            else if (ch == '\\')
            {
                if (chars.Peek() is '{' or '}' or '\\')
                {
                    chars.Next();
                    continue;
                }
                var (controlWord, value) = RtfEncoding.ParseRtfControlWord(chars);
                switch (controlWord)
                {
                    case "jpegblip": format = "jpeg"; break;
                    case "pngblip": format = "png"; break;
                    case "emfblip": format = "emf"; break;
                    case "wmetafile": format = "wmf"; break;
                    case "dibitmap": format = "bmp"; break;
                    case "bin":
                        for (int left = value ?? 0; left > 0 && chars.HasNext;)
                        {
                            int c = chars.Next();
                            left -= c == 0xFFFD ? 1 : RtfChars.Utf8Len(c);
                        }
                        break;
                }
            }
            else if (depth == 0 && RtfChars.IsAsciiHexDigit(ch)) hex.Append((char)ch);
        }

        return HexDecode(hex.ToString()) is { Length: > 0 } data ? new RtfImage { Format = format, Data = data } : null;
    }

    private static byte[]? HexDecode(string hex)
    {
        if ((hex.Length & 1) != 0)
            return null; // odd length: `hex::decode` errors
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            var hi = RtfEncoding.HexDigitToU8((byte)hex[i * 2]);
            var lo = RtfEncoding.HexDigitToU8((byte)hex[i * 2 + 1]);
            if (hi is null || lo is null)
                return null;
            bytes[i] = (byte)((hi.Value << 4) | lo.Value);
        }
        return bytes;
    }
}
