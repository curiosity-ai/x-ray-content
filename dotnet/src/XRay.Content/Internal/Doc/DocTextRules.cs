using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Doc;

/// <summary>What the characters of a <c>.doc</c> text stream mean: fields, special characters, line breaks.
/// Ports the text rules of <c>extraction/doc/mod.rs</c>.</summary>
internal static class DocTextRules
{
    /// <summary>Word field BEGIN marker. Text from here to <see cref="FieldSeparator"/> is the
    /// field <em>instruction</em> (<c>HYPERLINK "…"</c>, <c>PAGEREF _Toc1 \h</c>,
    /// <c>TOC \o "1-3"</c>), i.e. markup.</summary>
    private const char FieldBegin = '\x13';

    /// <summary>Word field SEPARATOR marker. Text from here to <see cref="FieldEnd"/> is the field
    /// <em>result</em> — the only part a reader sees, and the only part that is document
    /// text.</summary>
    private const char FieldSeparator = '\x14';

    /// <summary>Word field END marker.</summary>
    private const char FieldEnd = '\x15';

    /// <summary>
    /// Word non-breaking hyphen (<c>0x1E</c> in the binary text stream), emitted as U+2011.
    /// </summary>
    /// <remarks>
    /// This is a <em>visible</em> character — the reader sees a hyphen; the only thing
    /// "non-breaking" suppresses is a line break at that position. Dropping it welds the two
    /// halves of a compound together (<c>twenty-one</c> → <c>twentyone</c>), corrupting the word
    /// rather than merely losing formatting. U+2011 rather than ASCII <c>-</c> so that the same
    /// document saved as <c>.doc</c> and as <c>.docx</c> extracts to the same text: the DOCX
    /// parser maps <c>w:noBreakHyphen</c> — the same character in the modern serialization of the
    /// same Word document model — to U+2011.
    /// </remarks>
    private const char NonBreakingHyphen = '\u2011';

    /// <summary>
    /// For each <see cref="FieldBegin"/> in <paramref name="text"/>, in order of occurrence,
    /// whether it has a matching <see cref="FieldEnd"/>.
    /// </summary>
    /// <remarks>
    /// Fields nest — a <c>TOC</c> result is full of <c>PAGEREF</c> fields — so matching is
    /// innermost-first via a stack. Begins left on the stack at end of input are unterminated and
    /// reported as <c>false</c>; the caller deliberately does <em>not</em> treat one as opening a
    /// suppression region, because doing so would swallow the entire remainder of a document whose
    /// stream happens to carry one stray <c>0x13</c>. Degrading to the historical behaviour (the
    /// instruction leaks) is far cheaper than losing the document tail.
    /// </remarks>
    private static bool[] ScanFieldBeginTermination(ReadOnlySpan<char> text)
    {
        var terminated = new List<bool>();
        var open = new Stack<int>();

        foreach (char c in text)
        {
            if (c == FieldBegin)
            {
                terminated.Add(false);
                open.Push(terminated.Count - 1);
            }
            else if (c == FieldEnd && open.Count > 0)
            {
                // A stray END with nothing open is ignored rather than throwing: this is
                // user-supplied binary content.
                terminated[open.Pop()] = true;
            }
        }

        return terminated.ToArray();
    }

    /// <summary>
    /// For each character, whether it is field markup: a marker or part of an instruction. Computed over the
    /// whole text, because a field can open in one paragraph and close in another.
    /// </summary>
    /// <remarks>The text between <see cref="FieldBegin"/> and <see cref="FieldSeparator"/> is the instruction;
    /// a terminated field with no separator has no result and contributes nothing.</remarks>
    public static bool[] FieldMarkup(ReadOnlySpan<char> text)
    {
        var markup = new bool[text.Length];
        bool[] terminated = ScanFieldBeginTermination(text);
        int ordinal = 0;
        // One entry per open field, true while it is still in its instruction. Text is markup while any is,
        // so a PAGEREF inside a TOC instruction stays out after reaching its own separator.
        var fields = new Stack<bool>();
        int instructions = 0;

        for (int i = 0; i < text.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            switch (text[i])
            {
                case FieldBegin:
                    markup[i] = true;
                    if (terminated[ordinal++])
                    {
                        fields.Push(true);
                        instructions++;
                    }
                    break;
                case FieldSeparator:
                    markup[i] = true;
                    if (fields.TryPeek(out bool open) && open)
                    {
                        fields.Pop();
                        fields.Push(false);
                        instructions--;
                    }
                    break;
                case FieldEnd:
                    markup[i] = true;
                    if (fields.TryPop(out bool inInstruction) && inInstruction) instructions--;
                    break;
                default:
                    markup[i] = instructions > 0;
                    break;
            }
        }
        return markup;
    }

    /// <summary>A field marker, which stays when its text is deleted so that no instruction is left open.</summary>
    public static bool IsFieldMarker(char c) => c is FieldBegin or FieldSeparator or FieldEnd;

    /// <summary>A character as document text, or null when it is not text. The optional hyphen (0x1F) is
    /// invisible unless a line breaks there, so it goes too.</summary>
    private static char? Text(char c) => c switch
    {
        '\r' or '\x0B' or '\x0C' => '\n',
        '\x07' => '\t',
        '\x1E' => NonBreakingHyphen,
        '\n' or '\t' => c,
        < ' ' => null,
        _ => c,
    };

    /// <summary>
    /// Text of a run of characters with their scripts as annotations: special characters converted, more than
    /// one blank line closed up, trimmed. <paramref name="marks"/> are offsets into <paramref name="raw"/> in
    /// ascending order, moved to where they are in the result.
    /// </summary>
    public static (string Text, List<TextAnnotation> Annotations) Normalize(
        ReadOnlySpan<char> raw, ReadOnlySpan<DocScript> scripts, List<int>? marks = null)
    {
        var text = new StringBuilder(raw.Length);
        var annotations = new List<TextAnnotation>();
        uint bytes = 0;
        int newlines = 0, mark = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            while (mark < marks?.Count && marks[mark] <= i) marks[mark++] = text.Length;
            uint start = bytes;
            var script = i < scripts.Length ? scripts[i] : DocScript.Normal;
            if (char.IsSurrogate(raw[i]))
            {
                // Half a character is no text.
                if (!char.IsHighSurrogate(raw[i]) || i + 1 == raw.Length || !char.IsLowSurrogate(raw[i + 1])) continue;
                text.Append(raw[i++]).Append(raw[i]);
                bytes += 4;
                newlines = 0;
            }
            else
            {
                if (Text(raw[i]) is not { } c) continue;
                newlines = c == '\n' ? newlines + 1 : 0;
                if (newlines > 2) continue;
                text.Append(c);
                bytes += c < 0x80 ? 1u : c < 0x800 ? 2u : 3u;
            }

            if (script == DocScript.Normal) continue;
            var kind = script == DocScript.Superscript ? AnnotationKind.Tag.Superscript : AnnotationKind.Tag.Subscript;
            if (annotations.Count > 0 && annotations[^1].End == start && annotations[^1].Kind.Which == kind) annotations[^1].End = bytes;
            else annotations.Add(new TextAnnotation { Start = start, End = bytes, Kind = new AnnotationKind { Which = kind } });
        }

        string result = text.ToString();
        for (; mark < marks?.Count; mark++) marks[mark] = result.Length;
        var trimmed = AnnotatedText.Trim(result, annotations);
        int leading = result.Length - result.AsSpan().TrimStart().Length;
        for (int i = 0; i < marks?.Count; i++) marks[i] = Math.Clamp(marks[i] - leading, 0, trimmed.Text.Length);
        return trimmed;
    }

    /// <summary>Text of a whole stream without its field instructions.</summary>
    public static string Normalize(string raw)
    {
        bool[] markup = FieldMarkup(raw);
        var visible = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
            if (!markup[i]) visible.Append(raw[i]);
        return Normalize(visible.ToString(), default).Text;
    }
}
