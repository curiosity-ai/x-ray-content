using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Core;

/// <summary>
/// Holds a finished document to <see cref="SecurityLimits.MaxContentSize"/>, for the formats where
/// neither the size of the file nor any point in its parsing says how much text there will be: a PDF
/// is compressed, and most of an RTF or a notebook can be pictures.
/// </summary>
internal static class ContentLimit
{
    /// <summary>
    /// Keep the elements up to the limit, in reading order. The one the limit falls in keeps its start,
    /// and containers left open are closed. A warning is recorded when anything goes.
    /// </summary>
    public static void Apply(InternalDocument doc, SecurityLimits? limits)
    {
        var budget = new SecurityBudget(limits ?? new SecurityLimits());
        var elements = doc.Elements;
        int keep = 0;
        for (; keep < elements.Count; keep++)
        {
            Cancel.Every(keep, 0xFFF);
            var element = elements[keep];
            string text = budget.Fit(element.Text);
            if (!budget.Stopped) continue;
            if (text.Length > 0)
            {
                element.Text = text;
                element.Annotations = Clip(element.Annotations, text);
                keep++;
            }
            break;
        }
        if (!budget.Stopped) return;

        // Tables are cited by position, so only those at the end can go without renumbering the rest.
        var dropped = new HashSet<uint>();
        for (int i = keep; i < elements.Count; i++)
            if (elements[i].Kind.Tag == ElementKindTag.Table) dropped.Add(elements[i].Kind.TableIndex);
        for (int i = 0; i < keep; i++)
            if (elements[i].Kind.Tag == ElementKindTag.Table) dropped.Remove(elements[i].Kind.TableIndex);
        while (doc.Tables.Count > 0 && dropped.Contains((uint)(doc.Tables.Count - 1)))
            doc.Tables.RemoveAt(doc.Tables.Count - 1);

        elements.RemoveRange(keep, elements.Count - keep);
        var open = new Stack<ElementKind>();
        foreach (var element in elements)
        {
            switch (element.Kind.Tag)
            {
                case ElementKindTag.ListStart: open.Push(ElementKind.ListEnd); break;
                case ElementKindTag.QuoteStart: open.Push(ElementKind.QuoteEnd); break;
                case ElementKindTag.GroupStart: open.Push(ElementKind.GroupEnd); break;
                case ElementKindTag.ListEnd or ElementKindTag.QuoteEnd or ElementKindTag.GroupEnd:
                    if (open.Count > 0) open.Pop();
                    break;
            }
        }
        while (open.Count > 0) doc.PushElement(InternalElement.TextElement(open.Pop(), "", 0));
    }

    /// <summary>The annotations that still lie within <paramref name="text"/>, which was cut.</summary>
    public static List<TextAnnotation> Clip(List<TextAnnotation> annotations, string text)
    {
        // Their offsets are in bytes of UTF-8.
        uint length = (uint)Encoding.UTF8.GetByteCount(text);
        var kept = new List<TextAnnotation>(annotations.Count);
        foreach (var a in annotations)
            if (a.Start < length)
                kept.Add(a.End <= length ? a : new TextAnnotation { Start = a.Start, End = length, Kind = a.Kind });
        return kept;
    }
}
