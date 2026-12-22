// Ported from crates/xberg/src/extractors/pdf/mod.rs (select_native_pdf_document,
// structured_native_token_coverage, without_math_spans).
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Whether the headings and paragraphs built from a document still hold its text. Where they lost a good part of it,
/// the text itself is the better answer.
/// </summary>
internal static class PdfStructureFidelity
{
    private const int MinWords = 20;
    private const double MinShare = 0.70;

    /// <summary>Whether <paramref name="document"/> holds at least 70% of the words of <paramref name="nativeText"/>.</summary>
    internal static bool KeepsText(InternalDocument document, string nativeText) => Coverage(document, nativeText) is not < MinShare;

    /// <summary>The share of the text's words the document has, each counted once; null for a text of a few words.</summary>
    internal static double? Coverage(InternalDocument document, string nativeText)
    {
        var held = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bySpan = held.GetAlternateLookup<ReadOnlySpan<char>>();
        int step = 0;
        foreach (var element in document.Elements) Add(element.Text);
        foreach (var table in document.Tables)
            foreach (var row in table.Cells)
                foreach (string cell in row) Add(cell);

        int words = 0, matched = 0;
        foreach (var word in new Words(WithoutMath(nativeText)))
        {
            Cancel.Every(words++, 0xFFF);
            if (!bySpan.TryGetValue(word, out int left) || left == 0) continue;
            bySpan[word] = left - 1;
            matched++;
        }
        return words < MinWords ? null : (double)matched / words;

        void Add(string text)
        {
            foreach (var word in new Words(text))
            {
                Cancel.Every(step++, 0xFFF);
                bySpan.TryGetValue(word, out int count);
                bySpan[word] = count + 1;
            }
        }
    }

    /// <summary>
    /// The text without its <c>$..$</c> and <c>$$..$$</c>: both sides write a formula in their own TeX, which never matches.
    /// A lone <c>$</c> opens none.
    /// </summary>
    internal static string WithoutMath(string text)
    {
        int start = text.IndexOf('$');
        if (start < 0) return text;
        var kept = new StringBuilder(text.Length);
        int at = 0;
        for (; start >= 0; start = text.IndexOf('$', at))
        {
            string delimiter = start + 1 < text.Length && text[start + 1] == '$' ? "$$" : "$";
            int end = text.IndexOf(delimiter, start + delimiter.Length, StringComparison.Ordinal);
            if (end < 0) break;
            kept.Append(text, at, start - at).Append(' ');
            at = end + delimiter.Length;
        }
        return kept.Append(text, at, text.Length - at).ToString();
    }

    /// <summary>
    /// The words between white space without the ASCII punctuation around them; one with no letter or digit is none.
    /// Each character of Chinese, Japanese, Thai, Lao, Burmese and Khmer is a word of its own.
    /// </summary>
    /// <remarks>
    /// The last rule is not upstream's. These are written without spaces between words, so a line there is one word, which
    /// no longer matches once lines are joined to a paragraph: the headings were given up although no text was lost.
    /// </remarks>
    private ref struct Words(string text)
    {
        private ReadOnlySpan<char> _rest = text;

        public ReadOnlySpan<char> Current { get; private set; }

        public readonly Words GetEnumerator() => this;

        public bool MoveNext()
        {
            while (true)
            {
                _rest = _rest.TrimStart();
                if (_rest.IsEmpty) return false;
                int end = UnspacedLength(_rest);
                if (end == 0)
                    while (end < _rest.Length && !char.IsWhiteSpace(_rest[end]) && UnspacedLength(_rest[end..]) == 0) end++;
                var word = _rest[..end];
                _rest = _rest[end..];
                while (word.Length > 0 && IsAsciiPunctuation(word[0])) word = word[1..];
                while (word.Length > 0 && IsAsciiPunctuation(word[^1])) word = word[..^1];
                if (!HasLetterOrDigit(word)) continue;
                Current = word;
                return true;
            }
        }

        /// <summary>The length of the character the text starts with when its script has no spaces, else 0.</summary>
        private static int UnspacedLength(ReadOnlySpan<char> text)
        {
            if (text[0] < '\u0E00') return 0;
            Rune.DecodeFromUtf16(text, out var rune, out int length);
            return PdfSegmentSpacing.IsSoutheastAsian(rune)
                || rune.Value is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF) or (>= 0xFF66 and <= 0xFF9D)
                or (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x323AF)
                ? length : 0;
        }

        private static bool IsAsciiPunctuation(char c) => c is >= '!' and <= '~' && !char.IsAsciiLetterOrDigit(c);

        private static bool HasLetterOrDigit(ReadOnlySpan<char> word)
        {
            foreach (var rune in word.EnumerateRunes()) if (Rune.IsLetterOrDigit(rune)) return true;
            return false;
        }
    }
}
