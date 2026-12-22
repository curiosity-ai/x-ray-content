// Ported from xberg-native-pdf `object.rs` (`decode_pdf_text_string`, `strip_language_tags`).
using System.Text;
using XRay.Content.Internal.PdfOxide.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>Reading a text string of ISO 32000-1 §7.9.2.2.</summary>
internal static class PdfTextString
{
    /// <summary>
    /// UTF-16 with either byte-order mark, UTF-8 with one or without when the bytes are valid UTF-8, PDFDocEncoding
    /// otherwise; without language identifiers and trailing NULs.
    /// </summary>
    internal static string Decode(byte[] bytes)
    {
        string text = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : OxTextExtractor.DecodePdfTextString(bytes);
        return StripLanguageTags(text).TrimEnd('\0');
    }

    /// <summary>Remove the identifiers set between two ESC characters; one that is never closed stays.</summary>
    private static string StripLanguageTags(string text)
    {
        int start = text.IndexOf('\u001B');
        if (start < 0) return text;

        var kept = new StringBuilder(text.Length);
        int from = 0;
        while (start >= 0 && text.IndexOf('\u001B', start + 1) is >= 0 and var end)
        {
            kept.Append(text, from, start - from);
            from = end + 1;
            start = text.IndexOf('\u001B', from);
        }
        return kept.Append(text, from, text.Length - from).ToString();
    }
}
