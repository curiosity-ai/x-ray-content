using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Markup;

/// <summary>The kinds of block a footnote reference or an inline image is read in.</summary>
internal enum FootnoteRefHolderKind { Heading, Paragraph, ListItem, Table, TableCaption, DefinitionTerm, DefinitionDescription }

/// <summary>
/// The open block a footnote reference was read in: the block whose text surrounds it. A list item
/// carries its nesting depth, so a sublist's item never takes its parent's references. Ported from
/// `extractors/markdown_utils.rs`.
/// </summary>
internal readonly record struct FootnoteRefHolder(FootnoteRefHolderKind Kind, int Depth = 0)
{
    internal static FootnoteRefHolder Heading => new(FootnoteRefHolderKind.Heading);
    internal static FootnoteRefHolder Paragraph => new(FootnoteRefHolderKind.Paragraph);
    internal static FootnoteRefHolder Table => new(FootnoteRefHolderKind.Table);
    internal static FootnoteRefHolder TableCaption => new(FootnoteRefHolderKind.TableCaption);
    internal static FootnoteRefHolder DefinitionTerm => new(FootnoteRefHolderKind.DefinitionTerm);
    internal static FootnoteRefHolder DefinitionDescription => new(FootnoteRefHolderKind.DefinitionDescription);
    internal static FootnoteRefHolder ListItem(int depth) => new(FootnoteRefHolderKind.ListItem, depth);
}

/// <summary>
/// Footnote references waiting for the block that holds them. These extractors push a block when it
/// closes, and renderers attach a reference to the block it follows, so one pushed the moment it was
/// read would land on the block before.
/// </summary>
internal sealed class PendingFootnoteRefs
{
    private readonly List<(FootnoteRefHolder Holder, string Name)> _waiting = new();

    internal void Hold(FootnoteRefHolder holder, string name) => _waiting.Add((holder, name));

    /// <summary>Push the references read in <paramref name="holder"/>, once it is pushed itself.</summary>
    internal void Flush(InternalDocumentBuilder builder, FootnoteRefHolder holder)
    {
        if (_waiting.Count == 0) return;
        foreach (var (owner, name) in _waiting)
            if (owner == holder) builder.PushFootnoteRef(name, name, null);
        Discard(holder);
    }

    /// <summary>Drop the references read in <paramref name="holder"/>, because it is dropped itself.</summary>
    internal void Discard(FootnoteRefHolder holder) => _waiting.RemoveAll(entry => entry.Holder == holder);

    /// <summary>Push every reference still waiting, so a holder that never closed loses none.</summary>
    internal void FlushAll(InternalDocumentBuilder builder)
    {
        foreach (var (_, name) in _waiting) builder.PushFootnoteRef(name, name, null);
        _waiting.Clear();
    }
}

/// <summary>
/// The alternative text of images inside a block, waiting for the block. Plain output writes it where
/// the image stood; the formatted text of the block stays as it was.
/// </summary>
internal sealed class PendingInlineImages
{
    private readonly List<(FootnoteRefHolder Holder, int Offset, string Alt)> _waiting = new();

    /// <summary><paramref name="offset"/> counts characters of the block's untrimmed text.</summary>
    internal void Hold(FootnoteRefHolder holder, int offset, string alt) => _waiting.Add((holder, offset, alt));

    internal bool Contains(FootnoteRefHolder holder) => _waiting.Exists(entry => entry.Holder == holder);

    internal void Flush(InternalDocumentBuilder builder, FootnoteRefHolder holder, uint index, string rawText)
    {
        var entries = _waiting.FindAll(entry => entry.Holder == holder);
        if (entries.Count == 0) return;
        var text = new StringBuilder(rawText.Length);
        int consumed = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            int offset = entries[i].Offset;
            string label = entries[i].Alt;
            while (i + 1 < entries.Count && entries[i + 1].Offset == offset) label += entries[++i].Alt;
            if (offset > consumed) text.Append(rawText, consumed, offset - consumed);
            text.Append(label);
            // Only the space doubled by an image without a text is removed.
            bool doubled = label.Length == 0 && text.Length > 0 && text[^1] == ' '
                && offset < rawText.Length && rawText[offset] == ' ';
            consumed = doubled ? offset + 1 : offset;
        }
        text.Append(rawText, consumed, rawText.Length - consumed);
        builder.MergeAttribute(index, InternalElement.MarkdownPlainTextAttribute, text.ToString().Trim());
        _waiting.RemoveAll(entry => entry.Holder == holder);
    }
}

/// <summary>
/// The text of an open block with its annotations. Annotation offsets are UTF-8 bytes, so the byte
/// length is kept beside the text rather than measured at every marker.
/// </summary>
internal sealed class MarkdownBuffer
{
    private readonly StringBuilder _text = new();
    private readonly List<(AnnotationKind.Tag Tag, uint Start, int CharStart, string? Url, string? Title)> _open = new();
    private uint _bytes;

    internal List<TextAnnotation> Annotations { get; private set; } = new();
    internal int Length => _text.Length;

    internal void Append(string text)
    {
        _text.Append(text);
        _bytes += (uint)Encoding.UTF8.GetByteCount(text);
    }

    internal void AppendCode(string text)
    {
        uint start = _bytes;
        Append(text);
        if (start < _bytes)
            Annotations.Add(new TextAnnotation { Start = start, End = _bytes, Kind = new AnnotationKind { Which = AnnotationKind.Tag.Code } });
    }

    internal void Open(AnnotationKind.Tag tag, string? url = null, string? title = null) =>
        _open.Add((tag, _bytes, _text.Length, url, title));

    /// <summary>
    /// Close the innermost open span of a kind; for one that was opened here, answers its URL and text.
    /// </summary>
    internal (string? Url, string? Label)? Close(AnnotationKind.Tag tag)
    {
        int at = _open.FindLastIndex(span => span.Tag == tag);
        if (at < 0) return null;
        var (_, start, charStart, url, title) = _open[at];
        _open.RemoveAt(at);
        if (start >= _bytes) return (url, null);
        Annotations.Add(new TextAnnotation
        {
            Start = start,
            End = _bytes,
            Kind = new AnnotationKind { Which = tag, Url = url, Title = title },
        });
        return (url, tag == AnnotationKind.Tag.Link ? _text.ToString(charStart, _text.Length - charStart) : null);
    }

    internal void Clear()
    {
        _text.Clear();
        _bytes = 0;
        _open.Clear();
        Annotations = new List<TextAnnotation>();
    }

    public override string ToString() => _text.ToString();
}
