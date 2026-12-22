using System.Linq;
using System.Text;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The entries of an author-year bibliography, which carry no marker, as one list item each. Ports
/// <c>structure/references.rs</c>.
/// </summary>
public static partial class PdfStructure
{
    private static readonly HashSet<string> BibliographyTitles = new(StringComparer.Ordinal)
    {
        "references", "bibliography", "literature cited", "works cited", "reference list", "literature",
    };

    /// <summary>One or two author-shaped lines under a <c>References</c> heading can be prose.</summary>
    private const int MIN_BIBLIOGRAPHY_ENTRIES = 3;
    private const int MAX_SURNAME_WORDS = 3;
    private const int MAX_CITATION_KEY_CHARS = 80;
    private const int MAX_ENTRY_CONTINUATION_WORDS = 60;

    internal static void MarkAuthorYearBibliographyEntries(List<List<PdfParagraph>> pages)
    {
        // A section runs from its title to the next heading, across pages.
        var section = new List<(int Page, int Index, bool Opens)>();
        int entries = 0;
        bool open = false;
        for (int page = 0; page < pages.Count; page++)
            for (int i = 0; i < pages[page].Count; i++)
            {
                var paragraph = pages[page][i];
                if (paragraph.HeadingLevel is not null)
                {
                    Close();
                    open = IsBibliographyTitle(EffectiveText(paragraph));
                }
                else if (open)
                {
                    bool opens = IsBibliographyCandidate(paragraph) && OpensAuthorYearEntry(EffectiveText(paragraph).Trim());
                    if (opens) entries++;
                    section.Add((page, i, opens));
                }
            }
        Close();
        foreach (var page in pages) page.RemoveAll(p => ReferenceEquals(p, Consumed));

        void Close()
        {
            if (entries >= MIN_BIBLIOGRAPHY_ENTRIES) MarkSection(pages, section);
            section.Clear();
            entries = 0;
        }
    }

    /// <summary>
    /// An entry takes one continuation of any shape; a further one must open in lower case, or every short paragraph
    /// up to the next heading would fold into the last entry.
    /// </summary>
    private static void MarkSection(List<List<PdfParagraph>> pages, List<(int Page, int Index, bool Opens)> section)
    {
        PdfParagraph? entry = null;
        bool folded = false;
        int page = -1;
        foreach (var (at, index, opens) in section)
        {
            if (at != page) (page, entry) = (at, null);
            var paragraph = pages[at][index];
            if (!IsBibliographyCandidate(paragraph)) entry = null;
            else if (opens)
            {
                paragraph.IsListItem = true;
                (entry, folded) = (paragraph, false);
            }
            else if (entry is not null && paragraph.WordCount <= MAX_ENTRY_CONTINUATION_WORDS
                && (!folded || (Rune.DecodeFromUtf16(EffectiveText(paragraph).AsSpan().TrimStart(), out var first, out _)
                    == System.Buffers.OperationStatus.Done && Rune.IsLower(first))))
            {
                entry.Text = "";
                entry.BlockBbox = UnionBlockBbox(entry.BlockBbox, paragraph.BlockBbox);
                entry.Lines.AddRange(paragraph.Lines);
                entry.WordCount = ComputeWordCount("", entry.Lines);
                pages[at][index] = Consumed;
                folded = true;
            }
            else entry = null;
        }
    }

    /// <summary>Stands in the page's list for a paragraph folded into the one before it.</summary>
    private static readonly PdfParagraph Consumed = new();

    private static bool IsBibliographyCandidate(PdfParagraph paragraph) =>
        paragraph.HeadingLevel is null && !paragraph.IsListItem && !paragraph.IsCodeBlock && !paragraph.IsFormula
        && !paragraph.IsPageFurniture && paragraph.WordCount > 0;

    internal static bool IsBibliographyTitle(string text) =>
        BibliographyTitles.Contains(
            text.Trim().TrimStart("0123456789. IVX".ToCharArray()).TrimEnd(':', '.').Trim().ToLowerInvariant());

    /// <summary>
    /// A bracketed author-year key (<c>[Behrmann et al., 2022]</c>), or a surname, a comma and a given name or initial
    /// (<c>Avramov, D.,</c>) in an entry that also carries a year or further initials.
    /// </summary>
    internal static bool OpensAuthorYearEntry(string text)
    {
        if (text.Length > 0 && text[0] == '[')
        {
            int close = text.IndexOf(']');
            if (close < 0) return false;
            string key = text[1..close];
            return CharCount(key) <= MAX_CITATION_KEY_CHARS && key.Any(char.IsLetter) && HasYear(key);
        }

        int comma = text.IndexOf(',');
        if (comma < 0) return false;
        var surname = text[..comma].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (surname.Length is 0 or > MAX_SURNAME_WORDS || !char.IsUpper(surname[^1][0]) || !surname.All(IsNameWord)) return false;
        string rest = text[(comma + 1)..];
        return rest.StartsWith(' ') && rest.TrimStart() is { Length: > 0 } given && char.IsUpper(given[0])
            && (HasYear(text) || InitialCount(text) >= 2);
    }

    private static int CharCount(string text) => text.EnumerateRunes().Count();

    private static bool IsNameWord(string word) =>
        word.Any(char.IsLetter) && word.All(c => char.IsLetter(c) || c is '-' or '\'' or '\u2019' or '`' or '\\' or '.');

    /// <summary>Whether the text holds a four-digit year from 1800 to 2099.</summary>
    private static bool HasYear(string text)
    {
        for (int i = 0; i + 4 <= text.Length; i++)
            if (text.AsSpan(i, 2) is "18" or "19" or "20" && char.IsAsciiDigit(text[i + 2]) && char.IsAsciiDigit(text[i + 3])
                && (i == 0 || !char.IsAsciiDigit(text[i - 1])) && (i + 4 == text.Length || !char.IsAsciiDigit(text[i + 4]))) return true;
        return false;
    }

    /// <summary>Initials such as the <c>D.</c> of <c>Avramov, D.</c></summary>
    private static int InitialCount(string text)
    {
        int count = 0;
        for (int i = 0; i + 1 < text.Length; i++)
            if (char.IsUpper(text[i]) && text[i + 1] == '.' && (i == 0 || !char.IsLetter(text[i - 1]))) count++;
        return count;
    }
}
