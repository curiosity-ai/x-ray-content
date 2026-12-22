using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Rendering;

/// <summary>TeX as the text renderers read it. Port of the math helpers of <c>rendering/common.rs</c>.</summary>
internal static class TexText
{
    /// <summary>
    /// The TeX of a math annotation over <paramref name="span"/>, without its <c>$</c> or <c>$$</c>
    /// delimiters, or null when the kind is not math or the span is not delimited math.
    /// </summary>
    public static (string Tex, bool Display)? AnnotatedMath(string span, AnnotationKind kind)
    {
        if (kind.MathDisplay is not { } display) return null;
        if (!display && span.StartsWith("$$", StringComparison.Ordinal)) return null;

        string delimiter = display ? "$$" : "$";
        if (!span.StartsWith(delimiter, StringComparison.Ordinal)) return null;
        string rest = span[delimiter.Length..];
        if (!rest.EndsWith(delimiter, StringComparison.Ordinal)) return null;
        string literal = rest[..^delimiter.Length];
        if (literal.Length == 0 || literal[0] == '$') return null;
        if (literal[^1] == '$')
        {
            int backslashes = 0;
            for (int i = literal.Length - 2; i >= 0 && literal[i] == '\\'; i--) backslashes++;
            if (backslashes % 2 == 0) return null;
        }
        return (literal, display);
    }

    /// <summary>Whether <paramref name="annotation"/> marks delimited math in the UTF-8 text it belongs to.</summary>
    public static bool IsValidMath(ReadOnlySpan<byte> utf8, TextAnnotation annotation)
    {
        if (annotation.Kind.MathDisplay is null) return false;
        if (annotation.Start > annotation.End || annotation.End > utf8.Length) return false;
        if (!IsBoundary(utf8, annotation.Start) || !IsBoundary(utf8, annotation.End)) return false;
        string span = Encoding.UTF8.GetString(utf8[(int)annotation.Start..(int)annotation.End]);
        return AnnotatedMath(span, annotation.Kind) is not null;
    }

    private static bool IsBoundary(ReadOnlySpan<byte> utf8, uint index) =>
        index >= utf8.Length || (utf8[(int)index] & 0xC0) != 0x80;

    /// <summary>Where the comment of a TeX line starts: at its first <c>%</c> that is not escaped; -1 without one.</summary>
    public static int CommentStart(ReadOnlySpan<char> line)
    {
        int backslashes = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '%' && backslashes % 2 == 0) return i;
            backslashes = line[i] == '\\' ? backslashes + 1 : 0;
        }
        return -1;
    }

    public static bool HasComment(string tex)
    {
        foreach (string line in RenderCommon.SplitLines(tex))
            if (CommentStart(line) >= 0) return true;
        return false;
    }

    /// <summary>TeX on one line, without its comments, which would otherwise swallow the lines after them.</summary>
    public static string JoinLines(string tex)
    {
        if (tex.AsSpan().IndexOfAny("\r\n%") < 0) return tex.Trim();

        var joined = new StringBuilder(tex.Length);
        foreach (string line in tex.Split('\r', '\n'))
        {
            int comment = CommentStart(line);
            var kept = (comment < 0 ? line.AsSpan() : line.AsSpan(0, comment)).Trim();
            if (kept.Length == 0) continue;
            if (joined.Length > 0) joined.Append(' ');
            joined.Append(kept);
        }
        return joined.ToString();
    }
}
