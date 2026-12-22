using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal;

/// <summary>Text with annotations, whose offsets count UTF-8 bytes.</summary>
internal sealed class AnnotatedText
{
    private readonly StringBuilder _text = new();
    public readonly List<TextAnnotation> Annotations = new();
    public uint Length { get; private set; }

    public void Append(string text)
    {
        _text.Append(text);
        Length += (uint)Encoding.UTF8.GetByteCount(text);
    }

    /// <summary>Annotate from <paramref name="start"/> to the end, extending the same kind right before it.</summary>
    public void Annotate(uint start, AnnotationKind.Tag tag)
    {
        var last = Annotations.FindLast(a => a.Kind.Which == tag);
        if (last?.End == start) last.End = Length;
        else Annotations.Add(new TextAnnotation { Start = start, End = Length, Kind = new AnnotationKind { Which = tag } });
    }

    public void Annotated(string text, AnnotationKind kind)
    {
        uint start = Length;
        Append(text);
        Annotations.Add(new TextAnnotation { Start = start, End = Length, Kind = kind });
    }

    public void AppendAnnotated(string text, List<TextAnnotation> annotations)
    {
        uint offset = Length;
        Append(text);
        foreach (var a in annotations)
            Annotations.Add(new TextAnnotation { Start = a.Start + offset, End = a.End + offset, Kind = a.Kind });
    }

    public override string ToString() => _text.ToString();

    /// <summary>Trim the text and move its annotations along, dropping one that only covered what went.
    /// Ports <c>trim_text_and_annotations</c> (<c>types/builder.rs</c>).</summary>
    public static (string Text, List<TextAnnotation> Annotations) Trim(string text, List<TextAnnotation> annotations)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == text.Length || annotations.Count == 0) return (trimmed, annotations);

        uint start = (uint)Encoding.UTF8.GetByteCount(text.AsSpan(0, text.Length - text.AsSpan().TrimStart().Length));
        uint end = start + (uint)Encoding.UTF8.GetByteCount(trimmed);
        var kept = new List<TextAnnotation>();
        foreach (var a in annotations)
        {
            uint from = Math.Max(a.Start, start), to = Math.Min(a.End, end);
            if (from < to) kept.Add(new TextAnnotation { Start = from - start, End = to - start, Kind = a.Kind });
        }
        return (trimmed, kept);
    }
}
