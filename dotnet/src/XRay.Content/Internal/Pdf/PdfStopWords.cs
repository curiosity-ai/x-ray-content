using System.IO.Compression;
using System.Numerics;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Tells text of another language from English by whose function words it uses more
/// (<c>is_not_english</c>, <c>pdf/structure/text_repair.rs</c>). Read on first use, which only text with
/// an inferred space in <c>of i…</c> or <c>if l…</c> causes.
/// </summary>
/// <remarks>
/// <c>stopwords.txt.gz</c> holds upstream's 64 lists (<c>crates/xberg/stopwords/*.json</c>): a line for
/// each language, its code and then its words made of letters only, without the English words upstream
/// takes out (<c>STOPWORD_REMOVALS</c>).
/// </remarks>
internal static class PdfStopWords
{
    /// <summary>For each word, the languages that list it: one bit each, in the order of the file.</summary>
    private static readonly Lazy<(Dictionary<string, ulong> Words, int English)> Lists = new(Load);

    private static (Dictionary<string, ulong>, int) Load()
    {
        using var packed = typeof(PdfStopWords).Assembly.GetManifestResourceStream("XRay.Content.stopwords.txt.gz")!;
        using var reader = new StreamReader(new GZipStream(packed, CompressionMode.Decompress));
        var words = new Dictionary<string, ulong>(20_000, StringComparer.Ordinal);
        int language = 0, english = 0;
        for (; reader.ReadLine() is { } line; language++)
        {
            var list = line.Split(' ');
            if (list[0] == "en") english = language;
            foreach (string word in list.AsSpan(1))
                words[word] = words.GetValueOrDefault(word) | 1UL << language;
        }
        return (words, english);
    }

    /// <summary>
    /// Whether the words of <paramref name="text"/>, compared as written, are function words of some other
    /// language more often than of English. The two halves of a split ligature (<c>of icina</c>) do not vote.
    /// </summary>
    public static bool IsNotEnglish(string text)
    {
        var (words, english) = Lists.Value;
        var lookup = words.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<int> hits = stackalloc int[64];
        hits.Clear();

        var word = NextWord(text, 0);
        bool afterSplit = false;
        while (word.Start < word.End)
        {
            var next = NextWord(text, word.End);
            bool splits = text[word.End - 1] == 'f' && next.Start == word.End + 1 && next.Start < next.End
                && text[word.End] == ' ' && PdfTextRepairWitnesses.IsLigatureContinuation(text[next.Start]);
            if (!splits && !afterSplit && lookup.TryGetValue(text.AsSpan(word.Start..word.End), out ulong languages))
                for (; languages != 0; languages &= languages - 1) hits[BitOperations.TrailingZeroCount(languages)]++;
            afterSplit = splits;
            word = next;
        }
        foreach (int count in hits)
            if (count > hits[english]) return true;
        return false;
    }

    private static (int Start, int End) NextWord(string text, int from)
    {
        while (from < text.Length && !char.IsLetter(text[from])) from++;
        int end = from;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        return (from, end);
    }
}
