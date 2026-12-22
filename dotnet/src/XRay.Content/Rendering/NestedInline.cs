using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Rendering;

/// <summary>
/// Writes a text whose annotations may lie inside one another. Port of
/// <c>render_nested_annotated_text</c> in <c>crates/xberg/src/rendering/common.rs</c>.
/// </summary>
internal static class NestedInline
{
    /// <summary>Annotations over the same range consume no text as they nest, so their depth is bounded.</summary>
    private const int MaxDepth = 32;

    /// <param name="atomic">The whole markup of a span that holds no others, or null.</param>
    /// <param name="wrap">The markup around an already written span.</param>
    /// <param name="plain">Text outside every annotation.</param>
    public static string Render(
        string text,
        IReadOnlyList<TextAnnotation> annotations,
        Func<string, AnnotationKind, string?> atomic,
        Func<string, AnnotationKind, string> wrap,
        Func<string, string> plain)
        => annotations.Count == 0 ? plain(text) : Render(text, annotations, atomic, wrap, plain, 0);

    /// <summary>Whether any annotation marks delimited math in <paramref name="text"/>.</summary>
    public static bool HasMath(string text, IReadOnlyList<TextAnnotation> annotations)
    {
        byte[]? utf8 = null;
        foreach (var annotation in annotations)
            if (annotation.Kind.MathDisplay is not null && TexText.IsValidMath(utf8 ??= Encoding.UTF8.GetBytes(text), annotation))
                return true;
        return false;
    }

    /// <summary>Kinds that add no markup of their own: what lies inside one is dropped unless it is math.</summary>
    public static bool IsTransparent(AnnotationKind kind) =>
        kind.Which is AnnotationKind.Tag.Color or AnnotationKind.Tag.FontSize or AnnotationKind.Tag.Custom
        && kind.MathDisplay is null;

    /// <summary>Annotations in writing order, without math that is not delimited (<c>sorted_inline_annotations</c>).</summary>
    public static List<TextAnnotation> Sorted(byte[] utf8, IReadOnlyList<TextAnnotation> annotations) =>
        annotations
            .Where(a => a.Kind.MathDisplay is null || TexText.IsValidMath(utf8, a))
            .OrderBy(a => a.Start)
            .ThenByDescending(a => a.End >= a.Start ? a.End - a.Start : 0u)
            .ThenBy(a => a.Kind.Which == AnnotationKind.Tag.Link ? 0 : a.Kind.MathDisplay is null ? 1 : 2)
            .ToList();

    private static string Render(
        string text,
        IReadOnlyList<TextAnnotation> annotations,
        Func<string, AnnotationKind, string?> atomic,
        Func<string, AnnotationKind, string> wrap,
        Func<string, string> plain,
        int depth)
    {
        if (annotations.Count == 0 || depth >= MaxDepth) return plain(text);

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        var sorted = Sorted(utf8, annotations);
        var output = new StringBuilder(text.Length + 16);
        int position = 0;
        for (int index = 0; index < sorted.Count; index++)
        {
            Cancel.Every(index, 0xFFF);
            var annotation = sorted[index];
            int start = Ceil(utf8, annotation.Start);
            int end = Floor(utf8, annotation.End);
            if (start < position || start >= end) continue;

            if (start > position) output.Append(plain(Encoding.UTF8.GetString(utf8, position, start - position)));
            string span = Encoding.UTF8.GetString(utf8, start, end - start);
            if (atomic(span, annotation.Kind) is { } rendered)
            {
                output.Append(rendered);
            }
            else
            {
                var inner = Contained(utf8, sorted, index + 1, start, end);
                string content;
                if (!IsTransparent(annotation.Kind))
                    content = Render(span, inner, atomic, wrap, plain, depth + 1);
                else if (HasMath(span, inner))
                    content = Render(span, inner.FindAll(a => !IsTransparent(a.Kind)), atomic, wrap, plain, depth + 1);
                else
                    content = plain(span);
                output.Append(wrap(content, annotation.Kind));
            }
            position = end;
        }
        if (position < utf8.Length) output.Append(plain(Encoding.UTF8.GetString(utf8, position, utf8.Length - position)));
        return output.ToString();
    }

    private static List<TextAnnotation> Contained(byte[] utf8, List<TextAnnotation> sorted, int from, int start, int end)
    {
        var inner = new List<TextAnnotation>();
        for (int i = from; i < sorted.Count && sorted[i].Start < end; i++)
        {
            int innerStart = Ceil(utf8, sorted[i].Start);
            int innerEnd = Floor(utf8, sorted[i].End);
            if (innerStart < start || innerEnd > end || innerStart >= innerEnd) continue;
            inner.Add(new TextAnnotation
            {
                Start = (uint)(innerStart - start),
                End = (uint)(innerEnd - start),
                Kind = sorted[i].Kind,
            });
        }
        return inner;
    }

    private static int Ceil(byte[] utf8, uint offset)
    {
        int at = (int)Math.Min(offset, (uint)utf8.Length);
        while (at < utf8.Length && (utf8[at] & 0xC0) == 0x80) at++;
        return at;
    }

    private static int Floor(byte[] utf8, uint offset)
    {
        int at = (int)Math.Min(offset, (uint)utf8.Length);
        while (at > 0 && at < utf8.Length && (utf8[at] & 0xC0) == 0x80) at--;
        return at;
    }
}
