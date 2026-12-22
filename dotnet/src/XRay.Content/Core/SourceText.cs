using System.Text;
using XRay.Content.Internal.Email;
using XRay.Content.Types;

namespace XRay.Content.Core;

/// <summary>Text read from raw bytes, and whether some of them had no character in the encoding used.</summary>
internal readonly record struct DecodedSource(string Text, bool Lossy);

/// <summary>
/// Reads the bytes of a text format into a string: a byte-order mark first, then UTF-8, then the
/// encoding the document declares, then the encoding its bytes look like. The mark itself is never
/// part of the text. Ported from `utils/mod.rs` (<c>decode_markup_source</c>,
/// <c>decode_if_mostly_utf8</c>, <c>strip_bom</c>), <c>decode_xml_to_utf8</c>
/// (`utils/xml_utils.rs`) and <c>declared_html_encoding</c> (`extractors/html.rs`).
/// </summary>
/// <remarks>
/// Upstream detects an undeclared encoding with chardetng, and only in builds with its `quality`
/// feature; the others replace the bytes. <see cref="DetectEncoding"/> is a small managed stand-in
/// that tells the legacy encodings apart by the bytes their common characters use.
/// </remarks>
internal static class SourceText
{
    /// <summary>Decode text that declares no encoding of its own.</summary>
    internal static DecodedSource Decode(ReadOnlySpan<byte> content) => Decode(content, null, preferUtf8: true);

    /// <summary>Decode XML, honouring the encoding its declaration names (<c>decode_xml_to_utf8</c>).</summary>
    internal static DecodedSource DecodeXml(ReadOnlySpan<byte> content) =>
        Decode(content, DeclaredXmlEncoding(content), preferUtf8: false);

    /// <summary>
    /// Decode HTML. Valid UTF-8 is UTF-8 whatever the page says; otherwise the encoding a
    /// <c>&lt;meta&gt;</c> names is used, then an XML declaration's when detection loses characters.
    /// </summary>
    internal static DecodedSource DecodeHtml(ReadOnlySpan<byte> content)
    {
        var decoded = Decode(content, DeclaredHtmlEncoding(content), preferUtf8: true);
        if (decoded.Lossy && DeclaredXmlEncoding(content) is { } declared)
        {
            var retried = DecodeWith(declared, content);
            if (!retried.Lossy) return retried;
        }
        return decoded;
    }

    /// <summary>The text without a leading byte-order mark.</summary>
    internal static string StripBom(string text) =>
        text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    /// <summary>
    /// Tell the caller that characters were lost (<c>push_lossy_decode_warning</c>, `core/diagnostics.rs`).
    /// <paramref name="subject"/> names the input in the format's own words, e.g. "HTML source".
    /// </summary>
    internal static void WarnIfLossy(List<ProcessingWarning> warnings, DecodedSource decoded, string source, string subject)
    {
        if (!decoded.Lossy) return;
        warnings.Add(new ProcessingWarning
        {
            Source = source,
            Message = $"The {subject} is not valid UTF-8; the undecodable bytes were replaced with the Unicode "
                + "replacement character, so those characters are missing from the extracted text. "
                + "Re-encode the input as UTF-8 to recover them",
        });
    }

    private static DecodedSource Decode(ReadOnlySpan<byte> content, Encoding? declared, bool preferUtf8)
    {
        if (content.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) content = content[3..];
        else if (content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return DecodeWith(Encoding.Unicode, content[2..]);
        else if (content.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return DecodeWith(Encoding.BigEndianUnicode, content[2..]);
        else if (content.StartsWith("<\0"u8)) return DecodeWith(Encoding.Unicode, content);
        else if (content.StartsWith("\0<"u8)) return DecodeWith(Encoding.BigEndianUnicode, content);
        else if (!preferUtf8 && declared is not null) return DecodeWith(declared, content);

        if (System.Text.Unicode.Utf8.IsValid(content)) return new(Encoding.UTF8.GetString(content), false);
        if (declared is not null) return DecodeWith(declared, content);
        if (IsMostlyUtf8(content)) return new(Encoding.UTF8.GetString(content), true);
        return DecodeWith(DetectEncoding(content), content);
    }

    /// <summary>
    /// Whether the invalid bytes are at most a quarter of the multi-byte UTF-8 content. Such input is
    /// UTF-8 with a few stray bytes: reading it as a single-byte encoding would garble every valid
    /// character to save the stray ones (<c>decode_if_mostly_utf8</c>).
    /// </summary>
    private static bool IsMostlyUtf8(ReadOnlySpan<byte> content)
    {
        long valid = 0, invalid = 0;
        int i = 0, step = 0;
        while (i < content.Length)
        {
            Cancel.Every(step++, 0xFFFF);
            if (content[i] < 0x80) { i++; continue; }
            bool ok = Rune.DecodeFromUtf8(content[i..], out _, out int consumed) == System.Buffers.OperationStatus.Done;
            consumed = Math.Max(consumed, 1);
            if (ok) valid += consumed; else invalid += consumed;
            i += consumed;
        }
        return valid > 0 && invalid * 4 <= valid;
    }

    internal static DecodedSource DecodeWith(Encoding encoding, ReadOnlySpan<byte> content)
    {
        string text = StripBom(encoding.GetString(content));
        bool lossy = false;
        if (encoding.CodePage is not (1200 or 1201 or 65001) && !encoding.IsSingleByte)
        {
            // The .NET code pages answer an unmapped byte with a private-use character or a question
            // mark the input does not hold, where encoding_rs writes U+FFFD.
            int questions = content.Count((byte)'?');
            if (text.AsSpan().IndexOfAnyInRange('\uF700', '\uF8FF') >= 0)
            {
                text = string.Create(text.Length, text, static (span, source) =>
                {
                    for (int i = 0; i < span.Length; i++)
                        span[i] = source[i] is >= '\uF700' and <= '\uF8FF' ? '\uFFFD' : source[i];
                });
                lossy = true;
            }
            lossy |= text.AsSpan().Count('?') > questions;
        }
        return new(text, lossy || text.Contains('\uFFFD'));
    }

    // ── declared encodings ────────────────────────────────────────────────

    /// <summary>The encoding an XML declaration names, read from the first 256 bytes.</summary>
    private static Encoding? DeclaredXmlEncoding(ReadOnlySpan<byte> content)
    {
        string prolog = Encoding.Latin1.GetString(content[..Math.Min(content.Length, 256)]);
        int declaration = prolog.IndexOf("<?xml", StringComparison.Ordinal);
        if (declaration < 0) return null;
        int end = prolog.IndexOf("?>", declaration, StringComparison.Ordinal);
        int at = prolog.IndexOf("encoding", declaration, StringComparison.Ordinal);
        if (at < 0 || (end >= 0 && at > end)) return null;
        int open = prolog.IndexOfAny(['"', '\''], at);
        if (open < 0) return null;
        int close = prolog.IndexOfAny(['"', '\''], open + 1);
        return EncodingForLabel(close < 0 ? prolog[(open + 1)..] : prolog[(open + 1)..close]);
    }

    /// <summary>
    /// The encoding a <c>&lt;meta charset&gt;</c> or <c>&lt;meta http-equiv content="…charset=…"&gt;</c>
    /// names, read from the first 1024 bytes as browsers do.
    /// </summary>
    private static Encoding? DeclaredHtmlEncoding(ReadOnlySpan<byte> content)
    {
        string head = Encoding.Latin1.GetString(content[..Math.Min(content.Length, 1024)]);
        int at = 0;
        while ((at = head.IndexOf('<', at)) >= 0)
        {
            if (string.CompareOrdinal(head, at, "<!--", 0, 4) == 0)
            {
                int commentEnd = head.IndexOf("-->", at + 4, StringComparison.Ordinal);
                if (commentEnd < 0) return null;
                at = commentEnd + 3;
                continue;
            }
            int end = head.IndexOf('>', at);
            string tag = end < 0 ? head[at..] : head[at..end];
            at++;
            if (!tag.StartsWith("<meta", StringComparison.OrdinalIgnoreCase)) continue;
            int charset = tag.IndexOf("charset", StringComparison.OrdinalIgnoreCase);
            if (charset < 0) continue;
            var value = tag.AsSpan(charset + "charset".Length).TrimStart();
            if (!value.StartsWith("=")) continue;
            value = value[1..].TrimStart().TrimStart("\"'").TrimStart();
            int stop = value.IndexOfAny(" \t\r\n\f\"';/>");
            if (EncodingForLabel((stop < 0 ? value : value[..stop]).ToString()) is { } encoding) return encoding;
        }
        return null;
    }

    /// <summary>
    /// The encoding for a declared label, or null for an unknown one. A UTF-16 label is ignored: the
    /// declaration was just read one byte per character, so the document is not UTF-16.
    /// </summary>
    internal static Encoding? EncodingForLabel(string label)
    {
        label = label.Trim().ToLowerInvariant();
        if (label.Length == 0 || label.StartsWith("utf-16", StringComparison.Ordinal)
            || label is "utf-32" or "utf-7" or "iso-10646-ucs-2" or "ucs-2" or "unicode") return null;
        if (label is "gb2312" or "gbk" or "x-gbk" or "cp936" or "gb_2312-80") label = "gb18030";
        else if (label is "us-ascii" or "ascii" or "iso8859-1" or "iso_8859-1" or "latin-1" or "cp1252") label = "windows-1252";
        else if (label is "ks_c_5601-1987" or "cp949" or "euc-kr" or "ksc5601") return CodePage(949);
        else if (label is "windows-31j" or "cp932" or "ms932" or "sjis" or "shift-jis" or "x-sjis") return CodePage(932);
        else if (label is "iso-8859-9" or "latin5") return CodePage(1254);
        try { Encoding.GetEncoding(label); }
        catch (ArgumentException) { return null; }
        return CharsetDecoder.ResolveEncoding(label);
    }

    private static Encoding CodePage(int number) => Encoding.GetEncoding(number);

    // ── detection ─────────────────────────────────────────────────────────

    /// <summary>
    /// The legacy encoding the bytes look like; Windows-1252, which maps every byte, when none does.
    /// </summary>
    /// <remarks>
    /// Each multi-byte encoding is scored by the share of its double bytes that are common characters
    /// (kana, first-level ideographs, the Hangul block), each single-byte one by the share of its
    /// letters that are among the ten most frequent of its script. Western text differs from all of
    /// them in that its high bytes stand alone among ASCII letters.
    /// </remarks>
    internal static Encoding DetectEncoding(ReadOnlySpan<byte> content)
    {
        var sample = content[..Math.Min(content.Length, 1 << 18)];
        double best = 0.6;
        int page = 0;
        void Consider(int candidate, double score)
        {
            if (score <= best) return;
            best = score;
            page = candidate;
        }

        double western = WesternScore(sample);
        Consider(932, ShiftJisScore(sample));
        Consider(51932, DoubleByteScore(sample, 0xA1, DoubleByte.EucJp));
        Consider(949, DoubleByteScore(sample, 0x81, DoubleByte.EucKr));
        Consider(54936, DoubleByteScore(sample, 0x81, DoubleByte.Gb) * 0.97);
        Consider(950, DoubleByteScore(sample, 0x81, DoubleByte.Big5));
        if (page == 0 || western < 0.5)
        {
            foreach (var (candidate, common) in FrequentLetters)
                Consider(candidate, FrequentLetterScore(sample, common));
        }
        if (western >= best || page == 0) page = LooksCentralEuropean(sample) ? 1250 : 1252;
        return CodePage(page);
    }

    private enum DoubleByte { EucJp, EucKr, Gb, Big5 }

    private static double DoubleByteScore(ReadOnlySpan<byte> sample, byte firstLead, DoubleByte kind)
    {
        int pairs = 0, common = 0, errors = 0, kana = 0, lowTrails = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            byte lead = sample[i];
            if (lead < 0x80) continue;
            if (i + 1 >= sample.Length) break;
            byte trail = sample[i + 1];
            bool high = trail >= 0xA1 && trail != 0xFF;
            bool low = trail is >= 0x40 and <= 0x7E || (kind is DoubleByte.Gb or DoubleByte.EucKr && trail is >= 0x80 and <= 0xA0);
            if (lead < firstLead || lead == 0xFF || !(high || (low && kind != DoubleByte.EucJp))) { errors++; continue; }
            i++;
            pairs++;
            if (!high) lowTrails++;
            switch (kind)
            {
                case DoubleByte.EucJp:
                    if (lead is 0xA4 or 0xA5) { kana++; common++; }
                    else if (lead is 0xA1 or 0xA3 or (>= 0xB0 and <= 0xCF)) common++;
                    break;
                case DoubleByte.EucKr:
                    if (high && lead is 0xA1 or 0xA3 or (>= 0xB0 and <= 0xC8)) common++;
                    break;
                case DoubleByte.Gb:
                    if (high && lead is 0xA1 or 0xA3 or (>= 0xB0 and <= 0xD7)) common++;
                    break;
                case DoubleByte.Big5:
                    if (lead is >= 0xA1 and <= 0xC6) common++;
                    break;
            }
        }
        if (pairs == 0 || errors * 20 > pairs) return 0;
        if (kind == DoubleByte.EucJp && kana * 7 < pairs) return 0;
        if (kind == DoubleByte.Big5 && lowTrails * 10 < pairs) return 0;
        return (double)common / pairs;
    }

    private static double ShiftJisScore(ReadOnlySpan<byte> sample)
    {
        int units = 0, common = 0, errors = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            byte lead = sample[i];
            if (lead < 0x80) continue;
            if (lead is >= 0xA1 and <= 0xDF) { units++; continue; }
            if (i + 1 >= sample.Length) break;
            byte trail = sample[i + 1];
            if (lead is 0x80 or 0xA0 or > 0xFC || trail is < 0x40 or 0x7F or > 0xFC) { errors++; continue; }
            i++;
            units++;
            if (lead is (>= 0x81 and <= 0x83) or (>= 0x88 and <= 0x97)) common++;
        }
        return units == 0 || errors * 20 > units ? 0 : (double)common / units;
    }

    /// <summary>The bytes of the ten most frequent letters of a script, in each encoding of it.</summary>
    private static readonly (int CodePage, byte[] Common)[] FrequentLetters =
    [
        (1251, CodePageBytes(1251, "оеаинтсрвл")),
        (20866, CodePageBytes(20866, "оеаинтсрвл")),
        (1253, CodePageBytes(1253, "αοιετσνηυρ")),
        (1255, CodePageBytes(1255, "יוהלאבתרמש")),
        (1256, CodePageBytes(1256, "اليمونرتبه")),
    ];

    private static byte[] CodePageBytes(int codePage, string letters)
    {
        Encodings.Register();
        return Encoding.GetEncoding(codePage).GetBytes(letters);
    }

    private static double FrequentLetterScore(ReadOnlySpan<byte> sample, byte[] common)
    {
        int letters = 0, frequent = 0, longRun = 0, run = 0;
        foreach (byte b in sample)
        {
            if (b < 0xC0) { run = 0; continue; }
            if (++run >= 3) longRun++;
            letters++;
            if (Array.IndexOf(common, b) >= 0) frequent++;
        }
        return letters == 0 || longRun * 4 < letters ? 0 : Math.Min(1, frequent / (letters * 0.62));
    }

    /// <summary>The share of high bytes that read as Western letters standing among ASCII ones, or as punctuation.</summary>
    private static double WesternScore(ReadOnlySpan<byte> sample)
    {
        int high = 0, plausible = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            byte b = sample[i];
            if (b < 0x80) continue;
            high++;
            bool letter = b >= 0xC0 || b is 0x8A or 0x8C or 0x8E or 0x9A or 0x9C or 0x9E or 0x9F;
            bool before = i > 0 && sample[i - 1] >= 0x80, after = i + 1 < sample.Length && sample[i + 1] >= 0x80;
            if (letter ? !(before && after) && (!(before || after) || HasAsciiLetterBeside(sample, i))
                : b is 0x80 or 0x82 or 0x84 or 0x85 or 0x8B or (>= 0x91 and <= 0x97) or 0x99 or 0x9B or 0xA0
                    or (>= 0xA1 and <= 0xBF) && !(before && after))
                plausible++;
        }
        return high == 0 ? 0 : (double)plausible / high;
    }

    private static bool HasAsciiLetterBeside(ReadOnlySpan<byte> sample, int i) =>
        (i > 0 && char.IsAsciiLetter((char)sample[i - 1])) || (i + 1 < sample.Length && char.IsAsciiLetter((char)sample[i + 1]));

    /// <summary>
    /// Whether bytes that are symbols or controls in Windows-1252 stand inside words, which is what the
    /// letters of Polish, Czech or Hungarian look like in it.
    /// </summary>
    private static bool LooksCentralEuropean(ReadOnlySpan<byte> sample)
    {
        for (int i = 1; i + 1 < sample.Length; i++)
        {
            if (sample[i] is 0xB3 or 0xB9 or 0xBF or 0x9C or 0x9D or 0x9F or 0xBE or 0x8D or 0x8F or 0x9A or 0x9E
                && IsLetter(sample[i - 1]) && IsLetter(sample[i + 1])) return true;
        }
        return false;

        static bool IsLetter(byte b) => b >= 0xC0 || char.IsAsciiLetter((char)b);
    }
}
