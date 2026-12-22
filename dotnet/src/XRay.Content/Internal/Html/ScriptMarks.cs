using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Html;

/// <summary>
/// The superscripts and subscripts of a converted page. The conversion writes them between private marks,
/// so that text spelling a tag is never taken for one; a Markdown result turns the marks into
/// <c>&lt;sup&gt;</c>/<c>&lt;sub&gt;</c> (<c>sup_symbol</c>/<c>sub_symbol</c> of <c>extraction/html/converter.rs</c>),
/// and the document structure turns them into annotations (<c>rendering/table_scripts.rs</c> for cells).
/// </summary>
internal static class ScriptMarks
{
    // Unicode noncharacters, never valid in a document; the ones a source holds are dropped on the way in.
    private const char SupOpen = '\uFDD0', SupClose = '\uFDD1', SubOpen = '\uFDD2', SubClose = '\uFDD3';
    private static readonly char[] All = [SupOpen, SupClose, SubOpen, SubClose];

    public static char Open(bool super) => super ? SupOpen : SubOpen;
    public static char Close(bool super) => super ? SupClose : SubClose;

    /// <summary>How long the tag a mark stands for is, 0 for any other character.</summary>
    public static int TagLength(char mark) => mark is SupOpen or SubOpen ? 5 : mark is SupClose or SubClose ? 6 : 0;

    public static string Drop(string text) =>
        text.IndexOfAny(All) < 0 ? text : string.Concat(text.Split(All));

    public static string ToTags(string text) => text.IndexOfAny(All) < 0
        ? text
        : text.Replace(SupOpen.ToString(), "<sup>").Replace(SupClose.ToString(), "</sup>")
            .Replace(SubOpen.ToString(), "<sub>").Replace(SubClose.ToString(), "</sub>");

    /// <summary>The text without its marks, and the annotations they stood for.</summary>
    public static string ToAnnotations(string text, out List<TextAnnotation> annotations)
    {
        annotations = new();
        if (text.IndexOfAny(All) < 0) return text;

        var plain = new StringBuilder(text.Length);
        var open = new Stack<(bool Super, uint Start)>();
        uint bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            char c = rune.IsBmp ? (char)rune.Value : '\0';
            if (c is SupOpen or SubOpen) open.Push((c == SupOpen, bytes));
            else if (c is SupClose or SubClose)
            {
                if (open.Count == 0 || open.Peek().Super != (c == SupClose)) continue;
                var (super, start) = open.Pop();
                if (start == bytes) continue;
                annotations.Add(new TextAnnotation
                {
                    Start = start,
                    End = bytes,
                    Kind = new AnnotationKind { Which = super ? AnnotationKind.Tag.Superscript : AnnotationKind.Tag.Subscript },
                });
            }
            else
            {
                plain.Append(rune.ToString());
                bytes += (uint)rune.Utf8SequenceLength;
            }
        }
        annotations.Sort((a, b) => a.Start.CompareTo(b.Start));
        return plain.ToString();
    }
}
