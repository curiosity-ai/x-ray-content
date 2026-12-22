using System.Globalization;
using System.Text;

namespace XRay.Content.Internal.Commonmark;

/// <summary>
/// Block math and code that the Markdown renderer's text passes must leave as the writer wrote them.
/// Two Unicode noncharacters mark each span; the spans are cut out while the passes run. Port of
/// <c>crates/xberg/src/rendering/markdown/literal_span.rs</c>.
/// </summary>
internal static class LiteralSpan
{
    public const char Open = '\uFDD0';
    public const char Close = '\uFDD1';

    /// <summary>Replaces markers the document itself holds, so that every marker written is ours.</summary>
    public static string WithoutMarkers(string text) =>
        text.AsSpan().IndexOfAny(Open, Close) < 0 ? text : text.Replace(Open, '\uFFFD').Replace(Close, '\uFFFD');

    /// <summary>Marks <paramref name="text"/> as one span, with the closer ahead of a final line terminator.</summary>
    public static string Mark(string text)
    {
        if (text.Length == 0) return "";
        int terminator = text.EndsWith("\r\n", StringComparison.Ordinal) ? 2 : text[^1] == '\n' ? 1 : 0;
        return Open + text[..^terminator] + Close + text[^terminator..];
    }

    /// <summary>The output with each span replaced by its index between the markers, and the spans.</summary>
    public static (string Masked, List<string> Spans) Mask(string output)
    {
        var spans = new List<string>();
        int start = output.IndexOf(Open);
        if (start < 0) return (output, spans);

        var masked = new StringBuilder(output.Length);
        int copied = 0;
        while (start >= 0)
        {
            int end = output.IndexOf(Close, start + 1);
            if (end < 0) break;
            masked.Append(output, copied, start - copied)
                  .Append(Open).Append(spans.Count.ToString(CultureInfo.InvariantCulture)).Append(Close);
            spans.Add(output[(start + 1)..end]);
            copied = end + 1;
            start = output.IndexOf(Open, copied);
        }
        masked.Append(output, copied, output.Length - copied);
        return (masked.ToString(), spans);
    }

    public static string Restore(string masked, List<string> spans)
    {
        if (spans.Count == 0) return masked;

        var output = new StringBuilder(masked.Length);
        int position = 0;
        while (true)
        {
            int start = masked.IndexOf(Open, position);
            if (start < 0) break;
            output.Append(masked, position, start - position);
            int end = masked.IndexOf(Close, start + 1);
            if (end > start
                && int.TryParse(masked.AsSpan(start + 1, end - start - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                && index < spans.Count)
            {
                output.Append(spans[index]);
                position = end + 1;
            }
            else
            {
                output.Append(Open);
                position = start + 1;
            }
        }
        return output.Append(masked, position, masked.Length - position).ToString();
    }
}
