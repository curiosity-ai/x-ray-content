// Ported from crates/xberg/src/pdf/bookmarks.rs.
//
// Walks the document outline (bookmarks) from the catalog and resolves each
// item's destination to a page number, so the structure pipeline can recover
// headings the font-size classifier could not see.
using System;
using System.Collections.Generic;
using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>A resolved PDF outline item retained for structural recovery.</summary>
public sealed class PdfOutlineEntry
{
    /// <summary>The human-readable outline title.</summary>
    public string Title = "";

    /// <summary>Zero-based depth relative to the document's root outline items.</summary>
    public int Depth;

    /// <summary>One-based destination page, when the destination resolves within this PDF.</summary>
    public int? PageNumber;

    /// <summary>
    /// The entry as a link: an external URL (<c>/A /S /URI</c>) as a hyperlink, an internal
    /// destination as an anchor (<c>#name</c> or <c>#page=N</c>) carrying its page. Null when the
    /// item has neither.
    /// </summary>
    public Types.ExtractedUri? Uri;
}

internal static class PdfBookmarks
{
    private const int MaxOutlineDepth = 50;

    /// <summary>Upstream reads 500, which a handbook's outline passes.</summary>
    private const int MaxOutlineItems = 10_000;

    private const int MaxNameTreeDepth = 50;

    /// <summary>
    /// Named destinations and the tree nodes that hold them. Upstream reads 2,000 and 500. A document
    /// names far more places than its outline points to (one for every figure, citation and footnote),
    /// and they are sorted by name, so with either limit near that of the outline a bookmark would
    /// lose its page long before the outline is cut. A producer may also write one name to a node.
    /// </summary>
    private const int MaxNamedDestinations = 500_000;
    private const int MaxNameTreeNodes = 100_000;

    private const int MaxDestinationHops = 50;

    /// <summary>
    /// Outline entries in document order. Traversal is bounded independently of
    /// successfully decoded entries, and each indirect object is visited at most once, so
    /// a malformed outline cycle cannot recurse indefinitely.
    /// </summary>
    public static List<PdfOutlineEntry> ExtractOutlineEntries(PdfDocument doc)
    {
        var entries = new List<PdfOutlineEntry>();
        var catalog = doc.Catalog;
        if (catalog is null) return entries;
        var outlines = doc.Resolve(catalog.Get("Outlines")).AsDict();
        if (outlines?.Get("First") is not PdfRef first) return entries;

        var named = CollectNamedDestinations(doc, catalog);
        var pageNumbers = doc.PageNumbersByRef;
        var visited = new HashSet<PdfRef>();
        Walk(doc, first, 0, named, pageNumbers, visited, entries);
        return entries;
    }

    /// <summary>The URIs the outline carries, in document order (upstream's bookmark URIs).</summary>
    public static List<Types.ExtractedUri> ExtractBookmarkUris(IEnumerable<PdfOutlineEntry> entries)
    {
        var uris = new List<Types.ExtractedUri>();
        foreach (var e in entries) if (e.Uri is not null) uris.Add(e.Uri);
        return uris;
    }

    private static void Walk(
        PdfDocument doc, PdfRef? next, int depth,
        Dictionary<string, PdfObject> named, Dictionary<PdfRef, int> pageNumbers,
        HashSet<PdfRef> visited, List<PdfOutlineEntry> entries)
    {
        // Siblings are a loop and not a recursion: they are what there are thousands of.
        while (next is { } itemRef && !visited.Contains(itemRef))
        {
            Cancel.ThrowIfRequested();
            if (depth > MaxOutlineDepth)
            {
                LimitWarnings.Note("pdf_bookmark_depth", "pdf_bookmarks",
                    $"Bookmarks nested more than {MaxOutlineDepth} levels deep were not extracted.");
                return;
            }
            if (visited.Count >= MaxOutlineItems)
            {
                LimitWarnings.Note("pdf_bookmarks", "pdf_bookmarks",
                    $"Only the first {LimitWarnings.Number(MaxOutlineItems)} bookmarks were extracted.");
                return;
            }
            visited.Add(itemRef);

            var dict = doc.Resolve(itemRef).AsDict();
            if (dict is null) return;

            var entry = ExtractEntry(doc, dict, depth, named, pageNumbers);
            if (entry is not null) entries.Add(entry);

            Walk(doc, dict.Get("First") as PdfRef, depth + 1, named, pageNumbers, visited, entries);
            next = dict.Get("Next") as PdfRef;
        }
    }

    private static PdfOutlineEntry? ExtractEntry(
        PdfDocument doc, PdfDict dict, int depth,
        Dictionary<string, PdfObject> named, Dictionary<PdfRef, int> pageNumbers)
    {
        string? title = null;
        if (doc.Resolve(dict.Get("Title")).AsStringBytes() is { } bytes)
            title = PdfMetadataExtractor.DecodePdfString(bytes);

        int? pageNumber = ResolveDestination(doc, dict, named, pageNumbers);

        // The link form of the same item: /Dest first, then the action, as upstream does.
        var links = new PdfLinkResolver(doc, named, pageNumbers);
        var uri = links.DestinationUri(dict.Get("Dest"), title)
                  ?? links.ActionUri(doc.Resolve(dict.Get("A")).AsDict(), title);
        if (title is null && pageNumber is null) return null;

        return new PdfOutlineEntry { Title = title ?? "", Depth = depth, PageNumber = pageNumber, Uri = uri };
    }

    /// <summary>The item's page, from its /Dest or from a GoTo action's /D.</summary>
    private static int? ResolveDestination(
        PdfDocument doc, PdfDict dict,
        Dictionary<string, PdfObject> named, Dictionary<PdfRef, int> pageNumbers)
    {
        if (dict.Get("Dest") is { } dest)
        {
            int? page = ResolveDestinationObject(doc, dest, named, pageNumbers, new HashSet<string>(StringComparer.Ordinal), 0);
            if (page is not null) return page;
        }

        var action = doc.Resolve(dict.Get("A")).AsDict();
        if (action is null) return null;
        if (doc.Resolve(action.Get("S")).AsName() != "GoTo") return null;
        if (action.Get("D") is not { } d) return null;
        return ResolveDestinationObject(doc, d, named, pageNumbers, new HashSet<string>(StringComparer.Ordinal), 0);
    }

    internal static int? ResolveDestinationObject(
        PdfDocument doc, PdfObject destination,
        Dictionary<string, PdfObject> named, Dictionary<PdfRef, int> pageNumbers,
        HashSet<string> visitedNames, int hops)
    {
        if (hops > MaxDestinationHops) return null;

        // The page reference has to survive resolution, so read the array before
        // dereferencing anything inside it.
        if (destination is PdfRef && doc.Resolve(destination) is PdfArray resolvedArray)
            return PageOfDestinationArray(resolvedArray, pageNumbers);

        switch (destination)
        {
            case PdfArray array:
                return PageOfDestinationArray(array, pageNumbers);
            case PdfDict dict when dict.Get("D") is { } inner:
                return ResolveDestinationObject(doc, inner, named, pageNumbers, visitedNames, hops + 1);
            case PdfString s:
            {
                string name = Latin1(s.Bytes);
                if (!visitedNames.Add(name)) return null;
                return named.TryGetValue(name, out var target)
                    ? ResolveDestinationObject(doc, target, named, pageNumbers, visitedNames, hops + 1)
                    : null;
            }
            case PdfName n:
            {
                if (!visitedNames.Add(n.Value)) return null;
                return named.TryGetValue(n.Value, out var target)
                    ? ResolveDestinationObject(doc, target, named, pageNumbers, visitedNames, hops + 1)
                    : null;
            }
            default:
            {
                var asDict = doc.Resolve(destination).AsDict();
                if (asDict?.Get("D") is { } innerD)
                    return ResolveDestinationObject(doc, innerD, named, pageNumbers, visitedNames, hops + 1);
                return null;
            }
        }
    }

    private static int? PageOfDestinationArray(PdfArray array, Dictionary<PdfRef, int> pageNumbers)
    {
        if (array.Items.Count == 0) return null;
        return array.Items[0] is PdfRef pageRef && pageNumbers.TryGetValue(pageRef, out int number) ? number : null;
    }

    internal static Dictionary<string, PdfObject> CollectNamedDestinations(PdfDocument doc, PdfDict catalog)
    {
        var destinations = new Dictionary<string, PdfObject>(StringComparer.Ordinal);

        // The pre-1.2 form: /Dests is a plain name → destination dictionary.
        if (doc.Resolve(catalog.Get("Dests")).AsDict() is { } legacy)
            foreach (var kv in legacy.Map)
            {
                if (destinations.Count >= MaxNamedDestinations) { NoteDestinationsCut(); break; }
                destinations[kv.Key] = kv.Value;
            }

        var names = doc.Resolve(catalog.Get("Names")).AsDict();
        if (names?.Get("Dests") is { } dests)
            CollectNameTree(doc, dests, destinations, new NameTreeBudget(), 0);

        return destinations;
    }

    private sealed class NameTreeBudget
    {
        public readonly HashSet<PdfRef> Visited = new();
        public int AttemptedNodes;

        /// <summary>Entries read, which nodes sharing one array repeat without adding a destination.</summary>
        public int Entries;
    }

    private static void NoteDestinationsCut() =>
        LimitWarnings.Note("pdf_named_destinations", "pdf_bookmarks",
            "The document defines more named destinations than are read "
            + $"({LimitWarnings.Number(MaxNamedDestinations)} destinations in {LimitWarnings.Number(MaxNameTreeNodes)} "
            + "nodes), so some bookmarks and links may not name the page they lead to.");

    private static void CollectNameTree(
        PdfDocument doc, PdfObject obj, Dictionary<string, PdfObject> destinations, NameTreeBudget budget, int depth)
    {
        if (depth > MaxNameTreeDepth || budget.AttemptedNodes >= MaxNameTreeNodes) { NoteDestinationsCut(); return; }
        Cancel.ThrowIfRequested();
        budget.AttemptedNodes++;
        if (obj is PdfRef r && !budget.Visited.Add(r)) return;

        var dict = doc.Resolve(obj).AsDict();
        if (dict is null) return;

        if (doc.Resolve(dict.Get("Names")).AsArray() is { } pairs)
            for (int i = 0; i + 1 < pairs.Items.Count; i += 2)
            {
                if (destinations.Count >= MaxNamedDestinations || budget.Entries++ >= MaxNamedDestinations)
                {
                    NoteDestinationsCut();
                    break;
                }
                if (pairs.Items[i] is PdfString key) destinations[Latin1(key.Bytes)] = pairs.Items[i + 1];
                else if (pairs.Items[i] is PdfName nameKey) destinations[nameKey.Value] = pairs.Items[i + 1];
            }

        var kids = doc.Resolve(dict.Get("Kids")).AsArray();
        if (kids is null) return;
        foreach (var kid in kids.Items)
        {
            if (budget.AttemptedNodes >= MaxNameTreeNodes) { NoteDestinationsCut(); break; }
            CollectNameTree(doc, kid, destinations, budget, depth + 1);
        }
    }

    /// <summary>Destination names are byte strings; compare them as bytes, not as text.</summary>
    internal static string Latin1(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++) chars[i] = (char)bytes[i];
        return new string(chars);
    }
}
