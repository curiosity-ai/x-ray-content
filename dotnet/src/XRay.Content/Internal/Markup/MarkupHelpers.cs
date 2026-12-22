using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Markup;

/// <summary>
/// Shared helpers for the lightweight markup extractors (RST, Org, Typst, LaTeX, Jupyter).
/// Provides AnnotationKind/ExtractedUri factories mirroring the Rust helpers and a UTF-8
/// output buffer that tracks byte offsets so inline-markup annotations line up byte-for-byte
/// with the Rust extractors.
/// </summary>
internal static class MarkupHelpers
{
    /// <summary>
    /// What a figure says: its picture's alternative text and its caption, which are different things, so both unless
    /// they are the same words (<c>tag_handlers.rs::handle_close_figure</c>).
    /// </summary>
    internal static string? FigureText(string? alt, string? caption)
    {
        alt = alt?.Trim();
        caption = caption?.Trim();
        if (string.IsNullOrEmpty(caption)) return string.IsNullOrEmpty(alt) ? null : alt;
        return string.IsNullOrEmpty(alt) || alt == caption ? caption : $"{alt}. {caption}";
    }

    public static AnnotationKind Bold => new() { Which = AnnotationKind.Tag.Bold };
    public static AnnotationKind Italic => new() { Which = AnnotationKind.Tag.Italic };
    public static AnnotationKind Underline => new() { Which = AnnotationKind.Tag.Underline };
    public static AnnotationKind Strikethrough => new() { Which = AnnotationKind.Tag.Strikethrough };
    public static AnnotationKind Code => new() { Which = AnnotationKind.Tag.Code };
    public static AnnotationKind Link(string url, string? title) =>
        new() { Which = AnnotationKind.Tag.Link, Url = url, Title = title };

    public static UriKind ClassifyUri(string url)
    {
        if (url.StartsWith("mailto:", StringComparison.Ordinal)) return UriKind.Email;
        if (url.StartsWith("#", StringComparison.Ordinal)) return UriKind.Anchor;
        return UriKind.Hyperlink;
    }

    public static ExtractedUri Hyperlink(string url, string? label) =>
        new() { Url = url, Label = label, Page = null, Kind = ClassifyUri(url) };

    public static ExtractedUri Image(string url, string? label) =>
        new() { Url = url, Label = label, Page = null, Kind = UriKind.Image };

    public static ExtractedUri Citation(string url, string? label) =>
        new() { Url = url, Label = label, Page = null, Kind = UriKind.Citation };

    public static TextAnnotation Annotation(uint start, uint end, AnnotationKind kind) =>
        new() { Start = start, End = end, Kind = kind };

    /// <summary>Splits like Rust `str::lines()`: on '\n', stripping a trailing '\r',
    /// with no empty trailing line for a final newline.</summary>
    public static List<string> Lines(string s)
    {
        var res = new List<string>();
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            if (s[i] == '\n')
            {
                string line = s.Substring(start, i - start);
                if (line.EndsWith('\r')) line = line[..^1];
                res.Add(line);
                start = i + 1;
            }
        }
        if (start < s.Length)
        {
            string line = s.Substring(start);
            if (line.EndsWith('\r')) line = line[..^1];
            res.Add(line);
        }
        return res;
    }

    /// <summary>
    /// Finds the next occurrence of a delimiter for positions that only move forward, remembering the last answer,
    /// so a text full of openers without a closer is searched once instead of once per opener.
    /// </summary>
    internal sealed class ForwardSearch(Func<int, int> find)
    {
        private int _searchedFrom = int.MaxValue, _found;

        public ForwardSearch(string text, string needle)
            : this(from => from > text.Length ? -1 : text.IndexOf(needle, from, StringComparison.Ordinal)) { }

        public ForwardSearch(byte[] text, string needle) : this(IndexOfBytes(text, Encoding.ASCII.GetBytes(needle))) { }

        /// <summary>The first occurrence at or after <paramref name="from"/>, or -1.</summary>
        public int At(int from)
        {
            if (from >= _searchedFrom && (_found < 0 || _found >= from)) return _found;
            _searchedFrom = from;
            return _found = find(from);
        }

        private static Func<int, int> IndexOfBytes(byte[] text, byte[] needle) => from =>
            from < text.Length && text.AsSpan(from).IndexOf(needle) is var hit and >= 0 ? from + hit : -1;
    }

    /// <summary>
    /// The columns a character takes on a terminal: none for a combining mark, two for an East Asian wide one
    /// (UAX #11), else one.
    /// </summary>
    internal static int DisplayWidth(Rune rune)
    {
        if (Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format
            && rune.Value != 0xAD) return 0;
        return rune.Value is (>= 0x1100 and <= 0x115F) or (>= 0x2E80 and <= 0x303E) or (>= 0x3041 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0xA4CF) or (>= 0xA960 and <= 0xA97F) or (>= 0xAC00 and <= 0xD7A3) or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE30 and <= 0xFE6F) or (>= 0xFF00 and <= 0xFF60) or (>= 0xFFE0 and <= 0xFFE6)
            or (>= 0x1F300 and <= 0x1F64F) or (>= 0x1F680 and <= 0x1F6FF) or (>= 0x1F900 and <= 0x1F9FF)
            or (>= 0x20000 and <= 0x3FFFD) ? 2 : 1;
    }

    /// <summary>Rust `str::trim()` — trims Unicode whitespace from both ends.</summary>
    public static string Trim(string s) => s.Trim();
}

/// <summary>
/// A growable output buffer over UTF-8 bytes. Byte offsets returned by <see cref="Len"/>
/// match Rust `String::len()` semantics, so inline annotations computed against it are
/// byte-for-byte identical to the Rust extractors.
/// </summary>
internal sealed class Utf8Buf
{
    private readonly List<byte> _bytes = new();

    public uint Len => (uint)_bytes.Count;

    public bool EndsWith(string s) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_bytes).EndsWith(Encoding.UTF8.GetBytes(s));

    public void Append(string s)
    {
        if (s.Length == 0) return;
        _bytes.AddRange(Encoding.UTF8.GetBytes(s));
    }

    public void AppendByte(byte b) => _bytes.Add(b);

    public void AppendChar(char c) => Append(c.ToString());

    public override string ToString() => Encoding.UTF8.GetString(_bytes.ToArray());
}
