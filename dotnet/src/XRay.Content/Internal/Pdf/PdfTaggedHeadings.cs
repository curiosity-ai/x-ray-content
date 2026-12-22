// Port of the structure-tree heading roles: `structure_tree_page_roles` and `reliable_heading_content`
// (xberg/src/pdf/native/hierarchy.rs), and the heading map built from them
// (`build_heading_map_from_assigned_roles` .. `demote_assigned_roles`, xberg/src/pdf/structure/pipeline.rs).
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide.Structure;

namespace XRay.Content.Internal.Pdf;

/// <summary>Heading levels a tagged document declares, used in place of the font-size clusters.</summary>
internal static class PdfTaggedHeadings
{
    private const int MIN_HEADING_ELEMENTS = 3;
    private const int MIN_BLOCKS_FOR_FONT_HEADING = 5;
    private const float LOGICAL_BLOCK_FONT_TOLERANCE = 1.5f;
    private const int MAX_TITLE_SEGMENTS = 3;

    /// <summary>
    /// The heading level of each marked-content id, by page, or null when the document is not marked, is marked
    /// suspect, or declares fewer than three pieces of heading text.
    /// </summary>
    public static Dictionary<int, Dictionary<int, byte>>? RolesByPage(PdfDocument doc)
    {
        try
        {
            var mark = doc.Catalog?.Get("MarkInfo") is { } raw ? doc.Resolve(raw).AsDict() : null;
            if (mark?.Get("Marked").AsBool() is not true || mark.Get("Suspects").AsBool() is true) return null;
            return OxActualText.Tree(doc) is { } tree ? RolesByPage(tree) : null;
        }
        catch (Exception) when (Cancel.NotCancelling) { return null; }
    }

    internal static Dictionary<int, Dictionary<int, byte>>? RolesByPage(OxStructTreeRoot tree)
    {
        var pages = new Dictionary<int, Dictionary<int, byte>>();
        int headings = 0;
        // The parser bounds the depth of the tree.
        void Visit(OxStructElem element)
        {
            byte? level = LevelOf(element.Role);
            foreach (var child in element.Children)
            {
                if (child is OxStructChild.Elem nested) Visit(nested.Value);
                else if (child is OxStructChild.Mcr content)
                {
                    if (!pages.TryGetValue(content.Page, out var roles)) pages[content.Page] = roles = new();
                    if (level is { } l) { roles[content.Mcid] = l; headings++; }
                    else roles.Remove(content.Mcid);
                }
            }
        }
        foreach (var root in tree.RootElements) Visit(root);
        return headings < MIN_HEADING_ELEMENTS ? null : pages;
    }

    private static byte? LevelOf(string role) => role switch
    {
        "H" or "H1" => 1,
        "H2" => 2,
        "H3" => 3,
        "H4" => 4,
        "H5" => 5,
        "H6" => 6,
        _ => null,
    };

    /// <summary>
    /// The heading map of a tagged document: each size has the level most of its text declares. Clears the
    /// roles of a document with too little text to trust them, and ranks an untagged bold title set larger
    /// than every heading above them.
    /// </summary>
    public static List<(float centroid, byte? level)> HeadingMap(List<List<SegmentData>> pages)
    {
        var map = pages.SelectMany(page => page).Where(HasText)
            .GroupBy(segment => (int)MathF.Round(segment.FontSize * 10f, MidpointRounding.AwayFromZero))
            .Select(size =>
            {
                int total = size.Count();
                var most = MostFrequentLevel(size.Select(segment => segment.AssignedRole));
                return (centroid: size.Key / 10f, level: most is { } m && m.Count * 2 >= total ? m.Level : (byte?)null);
            })
            .OrderByDescending(entry => entry.centroid)
            .ToList();

        if (!map.Exists(entry => entry.level is not null)) return map;
        if (LogicalBlocks(pages) < MIN_BLOCKS_FOR_FONT_HEADING)
        {
            foreach (var segment in pages.SelectMany(page => page)) segment.AssignedRole = null;
            return new();
        }
        if (PromoteUntaggedTitle(map, pages))
            foreach (var segment in pages.SelectMany(page => page))
                if (segment.AssignedRole is { } role) segment.AssignedRole = (byte)Math.Min(role + 1, 6);
        return map;
    }

    /// <summary>The most frequent level and its count, the more prominent one in a tie.</summary>
    internal static (byte Level, int Count)? MostFrequentLevel(IEnumerable<byte?> levels)
    {
        var counts = new int[byte.MaxValue + 1];
        foreach (var level in levels) if (level is { } l) counts[l]++;
        int best = 0;
        for (int l = 1; l < counts.Length; l++) if (counts[l] > counts[best]) best = l;
        return counts[best] == 0 ? null : ((byte)best, counts[best]);
    }

    private static bool HasText(SegmentData segment) => !string.IsNullOrWhiteSpace(segment.Text);

    /// <summary>Runs of consecutive text of one role and size (`count_logical_blocks`).</summary>
    private static int LogicalBlocks(List<List<SegmentData>> pages)
    {
        int total = 0;
        foreach (var page in pages)
        {
            SegmentData? previous = null;
            foreach (var segment in page.Where(HasText))
            {
                if (previous is null || previous.AssignedRole != segment.AssignedRole
                    || !(MathF.Abs(previous.FontSize - segment.FontSize) <= LOGICAL_BLOCK_FONT_TOLERANCE)) total++;
                previous = segment;
            }
        }
        return total;
    }

    /// <summary>
    /// Word processors tag a document's title with a type that is no heading. Such a title, bold, larger than
    /// every tagged heading, in a few runs of which one is on the first page, becomes level 1 and the tagged
    /// headings move one level down (`promote_untagged_document_title`).
    /// </summary>
    private static bool PromoteUntaggedTitle(List<(float centroid, byte? level)> map, List<List<SegmentData>> pages)
    {
        float largestHeading = map.Where(entry => entry.level is not null).Max(entry => entry.centroid);
        int title = map.FindIndex(entry => entry.level is null && entry.centroid > largestHeading);
        if (title < 0) return false;

        float size = map[title].centroid;
        int runs = 0;
        bool onFirstPage = false;
        for (int page = 0; page < pages.Count; page++)
            foreach (var segment in pages[page].Where(HasText))
            {
                if (!(MathF.Abs(segment.FontSize - size) < 0.05f)) continue;
                if (++runs > MAX_TITLE_SEGMENTS || !segment.IsBold) return false;
                onFirstPage |= page == 0;
            }
        if (!onFirstPage) return false;

        for (int i = 0; i < map.Count; i++)
            if (map[i].level is { } level) map[i] = (map[i].centroid, (byte)Math.Min(level + 1, 6));
            else if (i == title) map[i] = (map[i].centroid, 1);
        return true;
    }
}
