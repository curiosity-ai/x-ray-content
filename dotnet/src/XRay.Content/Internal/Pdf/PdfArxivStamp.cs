using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The arXiv margin stamp: identifier with version, category and date. Ports
/// <c>crates/xberg/src/rendering/arxiv_stamp.rs</c> and <c>mark_arxiv_noise</c> from
/// <c>crates/xberg/src/pdf/structure/classify.rs</c>.
/// </summary>
/// <remarks>
/// A citation of a paper never carries the date after the category, so only the whole shape at
/// the end of a paragraph is a stamp, and a paragraph that merely cites one keeps its text.
/// </remarks>
internal static class PdfArxivStamp
{
    private const int MAX_STAMP_TAIL_CHARS = 160;
    private const float FALLBACK_PAGE_WIDTH_PTS = 612.0f;
    private const float FALLBACK_PAGE_HEIGHT_PTS = 792.0f;

    private const string Identifier = @"arXiv:[0-9]{4}\.[0-9]{4,5}v[0-9]+";
    private const string Category = @"\[[A-Za-z][A-Za-z0-9._-]*\]";
    private const string Date = @"[0-9]{1,2}\s+[A-Z][a-z]{2,8}\s+[0-9]{4}";

    private static readonly Regex Stamp = new(
        Identifier + @"\s*" + Category + @"\s*" + Date + @"\s*\z", RegexOptions.CultureInvariant);

    private static readonly Regex Parts = new(
        "^(?:" + Identifier + @")?\s*(?:" + Category + @")?\s*(?:" + Date + @")?\z", RegexOptions.CultureInvariant);

    /// <summary>Where a stamp that ends the text starts, or -1.</summary>
    public static int TrailingStampStart(string text)
    {
        int from = Math.Max(0, text.Length - MAX_STAMP_TAIL_CHARS);
        var match = Stamp.Match(text[from..]);
        if (!match.Success) return -1;
        int start = from + match.Index;
        return start == 0 || char.IsWhiteSpace(text[start - 1]) ? start : -1;
    }

    private static bool IsPartialStamp(string text)
    {
        text = text.Trim();
        return text.Length is > 0 and <= MAX_STAMP_TAIL_CHARS && Parts.IsMatch(text) && !Stamp.IsMatch(text);
    }

    public static void MarkNoise(List<List<PdfParagraph>> pages, Func<PdfParagraph, string> plainText)
    {
        foreach (var page in pages.Take(2))
        {
            MarkSplitStamp(page, plainText);
            foreach (var para in page)
            {
                if (para.IsPageFurniture) continue;
                string text = plainText(para).Trim();
                int start = TrailingStampStart(text);
                if (start < 0) continue;
                if (start == 0)
                {
                    para.IsPageFurniture = true;
                    para.HeadingLevel = null;
                }
                else DropTrailingWords(para, CountWords(text[start..]));
            }
        }
    }

    /// <summary>A stamp set as several runs down the margin reaches here as several paragraphs.</summary>
    private static void MarkSplitStamp(List<PdfParagraph> page, Func<PdfParagraph, string> plainText)
    {
        var parts = new List<(PdfParagraph Para, string Text)>();
        foreach (var para in page)
        {
            if (para.IsPageFurniture || para.WordCount > 8) continue;
            string text = plainText(para);
            if (IsPartialStamp(text)) parts.Add((para, text.Trim()));
        }
        if (parts.Count is 0 or > 16) return;

        string forward = string.Join(" ", parts.Select(p => p.Text));
        string reversed = string.Join(" ", parts.AsEnumerable().Reverse().Select(p => p.Text));
        if (TrailingStampStart(forward) != 0 && TrailingStampStart(reversed) != 0) return;
        if (!ShareOneMargin(parts.Select(p => p.Para), PageExtent(page))) return;
        foreach (var (para, _) in parts)
        {
            para.IsPageFurniture = true;
            para.HeadingLevel = null;
        }
    }

    private static float RemEuclid(float value, float modulus)
    {
        float r = value % modulus;
        return r < 0f ? r + modulus : r;
    }

    internal static bool ReadsUpOrDown(float rotation) => Math.Abs(RemEuclid(rotation, 180f) - 90f) < 45f;

    /// <summary>The run's extent across its reading direction, in page coordinates.</summary>
    private static (float Low, float High) AcrossExtent(SegmentData segment)
    {
        float thickness = Math.Max(segment.Height, segment.FontSize);
        float degrees = RemEuclid(segment.RotationDegrees, 360f);
        bool upOrDown = ReadsUpOrDown(degrees);
        float origin = upOrDown ? segment.X : segment.Y;
        bool flipped = upOrDown ? degrees < 180f : degrees is >= 90f and < 270f;
        return flipped ? (origin - thickness, origin) : (origin, origin + thickness);
    }

    private static (float Right, float Top) PageExtent(List<PdfParagraph> page)
    {
        float right = FALLBACK_PAGE_WIDTH_PTS, top = FALLBACK_PAGE_HEIGHT_PTS;
        foreach (var s in page.SelectMany(p => p.Lines).SelectMany(l => l.Segments))
        {
            right = Math.Max(right, ReadsUpOrDown(s.RotationDegrees) ? AcrossExtent(s).High : s.X + s.Width);
            top = Math.Max(top, s.Y + s.Height);
        }
        return (right, top);
    }

    /// <summary>Whether the parts lie in one line along one edge of the page.</summary>
    private static bool ShareOneMargin(IEnumerable<PdfParagraph> parts, (float Right, float Top) page)
    {
        const float sameRotationDegrees = 0.5f;
        const float marginZone = 0.1f;
        float? rotation = null;
        float bandLow = float.NegativeInfinity, bandHigh = float.PositiveInfinity;
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        foreach (var part in parts)
        {
            float partLow = float.PositiveInfinity, partHigh = float.NegativeInfinity;
            foreach (var segment in part.Lines.SelectMany(l => l.Segments))
            {
                float degrees = RemEuclid(segment.RotationDegrees, 360f);
                rotation ??= degrees;
                float apart = Math.Abs(rotation.Value - degrees);
                if (Math.Min(apart, 360f - apart) > sameRotationDegrees) return false;
                var (l, h) = AcrossExtent(segment);
                partLow = Math.Min(partLow, l);
                partHigh = Math.Max(partHigh, h);
            }
            if (partLow > partHigh) return false;
            bandLow = Math.Max(bandLow, partLow);
            bandHigh = Math.Min(bandHigh, partHigh);
            low = Math.Min(low, partLow);
            high = Math.Max(high, partHigh);
        }
        if (rotation is null || bandLow > bandHigh) return false;
        float across = ReadsUpOrDown(rotation.Value) ? page.Right : page.Top;
        float zone = across * marginZone;
        return low <= zone || across - high <= zone;
    }

    private static int CountWords(string text)
    {
        int count = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            bool space = char.IsWhiteSpace(c);
            if (!space && !inWord) count++;
            inWord = !space;
        }
        return count;
    }

    private static void DropTrailingWords(PdfParagraph para, int count)
    {
        for (int li = para.Lines.Count - 1; li >= 0; li--)
            for (int si = para.Lines[li].Segments.Count - 1; si >= 0; si--)
            {
                if (count == 0) return;
                var segment = para.Lines[li].Segments[si];
                int words = CountWords(segment.Text);
                if (words <= count)
                {
                    count -= words;
                    segment.Text = "";
                    continue;
                }
                int end = segment.Text.TrimEnd().Length;
                for (; count > 0; count--)
                {
                    while (end > 0 && !char.IsWhiteSpace(segment.Text[end - 1])) end--;
                    while (end > 0 && char.IsWhiteSpace(segment.Text[end - 1])) end--;
                }
                segment.Text = segment.Text[..end];
                return;
            }
    }
}
