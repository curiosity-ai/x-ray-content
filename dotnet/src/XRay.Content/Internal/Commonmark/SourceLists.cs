using XRay.Content.Rendering;
using XRay.Content.Types;

namespace XRay.Content.Internal.Commonmark;

/// <summary>
/// Keeps the numbers a source printed on its list items: a run is one ordered list only while its numbers
/// follow each other. Port of <c>crates/xberg/src/rendering/comrak_bridge/source_lists.rs</c>.
/// </summary>
internal static class SourceLists
{
    /// <summary>The largest number a CommonMark list item can carry.</summary>
    private const int MaxOrdinal = 999_999_999;

    private static int? PreviousOrdinal(MdNode list) =>
        list.LastChild is { Type: NodeType.Item } item ? item.List.Start : null;

    /// <summary>
    /// The list an item numbered <paramref name="ordinal"/> belongs to, given the open list or container
    /// it was found in, with the number the item gets. <paramref name="replace"/> is called when a new
    /// list takes the open one's place.
    /// </summary>
    public static (MdNode List, NodeList Item) ItemParent(MdNode parent, NodeList requested, int? ordinal, Action<MdNode> replace)
    {
        if (parent.Type != NodeType.List)
        {
            var implicitList = new MdNode(NodeType.List) { List = requested };
            parent.Append(implicitList);
            return (implicitList, requested);
        }

        if (parent.FirstChild is null)
        {
            if (ContinuedList(parent, requested, ordinal) is { } continued)
            {
                parent.Detach();
                replace(continued);
                return (continued, requested);
            }
            parent.List = requested;
            return (parent, requested);
        }

        int? next = PreviousOrdinal(parent) is { } previous && previous < MaxOrdinal ? previous + 1 : null;
        bool compatible = parent.List.ListType == requested.ListType
            && (requested.ListType == ListType.Bullet || (next is not null && (ordinal is null || ordinal == next)));
        if (compatible)
        {
            if (requested.ListType == ListType.Ordered) requested.Start = next ?? parent.List.Start;
            return (parent, requested);
        }

        var list = new MdNode(NodeType.List) { List = requested };
        parent.InsertAfter(list);
        replace(list);
        return (list, requested);
    }

    /// <summary>
    /// The ordered list directly before a still-empty one whose last number the first item continues. A PDF
    /// closes a list at every page end, so a numbered run arrives as several lists.
    /// </summary>
    private static MdNode? ContinuedList(MdNode list, NodeList requested, int? ordinal)
    {
        if (ordinal is null || requested.ListType != ListType.Ordered) return null;
        return list.Prev is { Type: NodeType.List, List.ListType: ListType.Ordered } previous
            && PreviousOrdinal(previous) is { } last && last + 1L == ordinal
            ? previous
            : null;
    }

    private sealed class Pending
    {
        public readonly List<int> Alphabetic = new();
        public bool Decimal;
        public bool Flat;
    }

    /// <summary>
    /// The items written as plain paragraphs: the lettered clauses (<c>a.</c>) between the numbered ones of
    /// a list that has no nesting.
    /// </summary>
    public static HashSet<int> ParagraphItems(List<InternalElement> elements)
    {
        var lists = new Stack<Pending>();
        var paragraphs = new HashSet<int>();
        for (int i = 0; i < elements.Count; i++)
        {
            var element = elements[i];
            if (!RenderCommon.IsBodyElement(element)) continue;
            switch (element.Kind.Tag)
            {
                case ElementKindTag.ListStart:
                    if (lists.TryPeek(out var outer)) outer.Flat = false;
                    lists.Push(new Pending { Flat = element.Kind.Ordered && lists.Count == 0 });
                    break;
                case ElementKindTag.ListEnd:
                    if (lists.TryPop(out var closed) && closed is { Flat: true, Decimal: true })
                        paragraphs.UnionWith(closed.Alphabetic);
                    break;
                case ElementKindTag.ListItem:
                    if (!element.Kind.Ordered || !lists.TryPeek(out var list) || element.ListItemSourceLabel is not { } label)
                        break;
                    list.Decimal |= RenderCommon.DecimalOrdinal(label) is not null;
                    if (label is [var letter, '.'] && char.IsAsciiLetter(letter)) list.Alphabetic.Add(i);
                    break;
                default:
                    if (lists.TryPeek(out var open)) open.Flat = false;
                    break;
            }
        }
        return paragraphs;
    }

    /// <summary>
    /// Opens the paragraph a lettered clause is written as, after what the list holds so far. The empty list
    /// behind it takes the items that follow; <paramref name="replace"/> makes it the open one.
    /// </summary>
    public static MdNode Paragraph(MdNode parent, Action<MdNode> replace)
    {
        var cursor = parent;
        if (parent.FirstChild is not null)
        {
            cursor = new MdNode(parent.Type) { List = parent.List };
            parent.InsertAfter(cursor);
        }
        replace(cursor);
        var paragraph = new MdNode(NodeType.Paragraph);
        cursor.InsertBefore(paragraph);
        return paragraph;
    }
}
