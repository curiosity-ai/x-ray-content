namespace XRay.Content.Internal;

/// <summary>Base64 as documents hold it.</summary>
internal static class Base64Text
{
    /// <summary>
    /// <see cref="Convert.FromBase64String"/>, also for text whose last symbol before the padding has unused bits set.
    /// .NET 11 rejects those (RFC 4648 3.5 allows it); careless encoders write them, and the data is whole.
    /// </summary>
    /// <exception cref="FormatException">The text is not base64.</exception>
    internal static byte[] Decode(string text)
    {
        int end = text.Length, padding = 0;
        while (end > 0 && (text[end - 1] == '=' || char.IsWhiteSpace(text[end - 1])))
            if (text[--end] == '=') padding++;
        if (end == 0 || padding is not (1 or 2)) return Convert.FromBase64String(text);

        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        int value = Alphabet.IndexOf(text[end - 1]);
        int kept = value & (padding == 2 ? 0b110000 : 0b111100);
        if (value < 0 || kept == value) return Convert.FromBase64String(text);
        return Convert.FromBase64String(string.Concat(text.AsSpan(0, end - 1), Alphabet.AsSpan(kept, 1), text.AsSpan(end)));
    }
}
