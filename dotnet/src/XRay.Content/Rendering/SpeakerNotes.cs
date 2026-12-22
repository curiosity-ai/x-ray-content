using System.Text;
using XRay.Content.Internal.Djot;
using XRay.Content.Types;

namespace XRay.Content.Rendering;

/// <summary>
/// How each markup writes the speaker notes of a slide. They are part of what a deck says and not of what a
/// slide shows, so each uses what it has for that: Markdown a comment, which is how Marp keeps notes, HTML an
/// <c>aside</c> of class <c>notes</c>, as reveal.js does, and Djot a div of class <c>notes</c>, as Pandoc does.
/// Upstream leaves the notes of a .pptx out of the text.
/// </summary>
internal static class SpeakerNotes
{
    /// <summary>The <c>format</c> of the raw block that holds the notes of one slide.</summary>
    public const string Format = "speaker-notes";

    /// <summary>The same for an OpenDocument presentation, under the name upstream gives it.</summary>
    public const string OdpFormat = "odp-speaker-notes";

    public static bool Is(InternalElement element) => Is(element.Kind, element.Attributes);

    public static bool Is(ElementKind kind, Dictionary<string, string>? attributes) =>
        kind.Tag == ElementKindTag.RawBlock
        && attributes is not null && attributes.TryGetValue("format", out var format)
        && format is Format or OdpFormat;

    /// <summary>
    /// A comment, always on several lines. Notes that hold the end of a comment would let the rest of
    /// themselves out of it, so its <c>&gt;</c> is written as a reference.
    /// </summary>
    public static string Markdown(string notes) =>
        "<!-- Speaker notes:\n"
        + notes.Trim().Replace("-->", "--&gt;", StringComparison.Ordinal).Replace("--!>", "--!&gt;", StringComparison.Ordinal)
        + "\n-->";

    /// <summary>One paragraph for each line of the notes.</summary>
    public static string Html(string notes, string classPrefix = "")
    {
        var html = new StringBuilder("<aside class=\"").Append(classPrefix).Append("notes\">\n");
        foreach (string line in Lines(notes))
            html.Append("<p>")
                .Append(line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;"))
                .Append("</p>\n");
        return html.Append("</aside>\n").ToString();
    }

    public static string Djot(string notes) =>
        "::: notes\n" + string.Join("\n\n", Lines(notes).Select(line => DjotText.Annotated(line, []))) + "\n:::\n\n";

    private static IEnumerable<string> Lines(string notes) =>
        notes.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);
}
