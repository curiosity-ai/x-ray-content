// Ported from xberg-native-pdf `extractors/text/ocr_layer_rows.rs`.
using System;
using System.Collections.Generic;
using System.Linq;

namespace XRay.Content.Internal.PdfOxide.Text;

internal sealed partial class OxTextExtractor
{
    /// <summary>How far below a row's topmost baseline, in ems of the larger word, a word still belongs to the row.</summary>
    private const float OcrRowBaselineSpreadEm = 0.4f;
    /// <summary>No size above this multiple of the page's median widens a row's reach.</summary>
    private const float OcrRowReachMaxSizeRatio = 1.5f;
    /// <summary>Words of one title sit a space apart, headings of two columns a gutter apart.</summary>
    private const float OcrTitleWordGapEm = 1.0f;
    /// <summary>A wider gap is a gutter or a table column; the text on either side is leveled on its own.</summary>
    private const float OcrRunMaxWordGapEm = 3.0f;
    private const int OcrMinMeasuredRunWords = 3;
    private const int OcrMinMeasuredRuns = 3;
    /// <summary>The spread of sizes on one line from which the layer sizes each word by its box.</summary>
    private const float OcrMinSizeNoiseRatio = 1.4f;
    /// <summary>A layer set in type has a handful of sizes; one sized by its boxes has one per word.</summary>
    private const int OcrMinDistinctWordSizes = 8;
    /// <summary>The share of lines on one baseline from which the layer is set in type.</summary>
    private const float OcrMaxOneBaselineRunShare = 0.5f;
    private const float OcrSameBaselinePt = 0.05f;
    /// <summary>The port's own bound on how many words of a row are compared with the next.</summary>
    private const int OcrMaxTitleWords = 1024;

    /// <summary>
    /// Give each printed line of a page's OCR layer one baseline and one size, when the layer places and sizes each
    /// word by its box on the scan. Every later pass reads that jitter as layout: lines split in two rows, larger words
    /// become headings, smaller ones superscripts.
    /// </summary>
    private void LevelOcrLayerRows()
    {
        List<OxTextSpan> members = Spans.FindAll(static span => span.OcrLayer
            && span.RotationDegrees == 0f && span.Wmode == 0 && float.IsFinite(span.FontSize) && span.FontSize > 0f
            && float.IsFinite(span.Bbox.X) && float.IsFinite(span.Bbox.Y)
            && float.IsFinite(span.Bbox.Width) && float.IsFinite(span.Bbox.Height));
        List<float> sizes = WordSizes(members);
        if (sizes.Select(static size => (long)MathF.Round(size * 100f, MidpointRounding.AwayFromZero)).Distinct().Count()
            < OcrMinDistinctWordSizes) return;

        float pageSize = Median(sizes);
        List<List<OxTextSpan>> runs = OcrWordRuns(members, pageSize);
        if (OneBaselineRunShare(runs) >= OcrMaxOneBaselineRunShare) return;
        if (OcrSizeNoise(runs) is not { } noise) return;

        float band = MathF.Sqrt(noise);
        foreach (List<OxTextSpan> run in runs)
        {
            List<float> runSizes = WordSizes(run);
            if (runSizes.Count == 0) continue;
            float runSize = Median(runSizes);
            // A difference within the noise between the words of one line is no evidence of a heading.
            float size = MathF.Max(runSize / pageSize, pageSize / runSize) <= band ? pageSize : runSize;
            float baseline = run.Where(IsWord).Max(static span => span.Bbox.Y);
            foreach (OxTextSpan span in run)
            {
                OxRect box = span.Bbox;
                span.Bbox = new OxRect(box.X, baseline, box.Width, box.Height * (size / span.FontSize));
                span.FontSize = size;
            }
        }
    }

    private static bool IsWord(OxTextSpan span) => !string.IsNullOrWhiteSpace(span.Text);

    private static List<float> WordSizes(List<OxTextSpan> spans) =>
        spans.Where(IsWord).Select(static span => span.FontSize).ToList();

    private static float Median(List<float> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    /// <summary>The members in rows hung from their topmost baseline, each cut where a gap is wider than words leave.</summary>
    private static List<List<OxTextSpan>> OcrWordRuns(List<OxTextSpan> members, float pageSize)
    {
        float reachCap = pageSize * OcrRowReachMaxSizeRatio;
        var rows = new List<List<OxTextSpan>>();
        foreach (OxTextSpan span in members.OrderByDescending(static s => s.Bbox.Y).ThenBy(static s => s.Bbox.X))
        {
            if (rows.Count > 0 && Joins(rows[^1], span)) rows[^1].Add(span);
            else rows.Add([span]);
        }

        var runs = new List<List<OxTextSpan>>();
        foreach (List<OxTextSpan> row in rows)
        {
            Core.Cancel.ThrowIfRequested();
            if (!row.Exists(IsWord)) continue;
            var run = new List<OxTextSpan>();
            float right = float.NegativeInfinity;
            foreach (OxTextSpan span in row.OrderBy(static s => s.Bbox.X))
            {
                if (run.Count > 0 && span.Bbox.X - right > OcrRunMaxWordGapEm * MathF.Min(span.FontSize, run[^1].FontSize))
                {
                    runs.Add(run);
                    run = [];
                    right = float.NegativeInfinity;
                }
                right = MathF.Max(right, span.Bbox.X + span.Bbox.Width);
                run.Add(span);
            }
            runs.Add(run);
        }
        return runs;

        bool Joins(List<OxTextSpan> row, OxTextSpan span)
        {
            float size = row[0].FontSize, drop = row[0].Bbox.Y - span.Bbox.Y;
            if (drop <= OcrRowBaselineSpreadEm * MathF.Min(MathF.Max(size, span.FontSize), reachCap)) return true;
            float titleSize = MathF.Min(size, span.FontSize);
            return drop <= OcrRowBaselineSpreadEm * titleSize
                && row.FindLastIndex(row.Count - 1, Math.Min(row.Count, OcrMaxTitleWords), member => MathF.Max(
                    span.Bbox.X - (member.Bbox.X + member.Bbox.Width),
                    member.Bbox.X - (span.Bbox.X + span.Bbox.Width)) <= OcrTitleWordGapEm * titleSize) >= 0;
        }
    }

    /// <summary>The median ratio of largest to smallest word within a run, when it amounts to noise.</summary>
    private static float? OcrSizeNoise(List<List<OxTextSpan>> runs)
    {
        List<float> ratios = runs.Select(WordSizes)
            .Where(static sizes => sizes.Count >= OcrMinMeasuredRunWords)
            .Select(static sizes => sizes.Max() / sizes.Min())
            .ToList();
        if (ratios.Count < OcrMinMeasuredRuns) return null;
        float ratio = Median(ratios);
        return ratio >= OcrMinSizeNoiseRatio ? ratio : null;
    }

    private static float OneBaselineRunShare(List<List<OxTextSpan>> runs)
    {
        int multiWord = 0, oneBaseline = 0;
        foreach (List<OxTextSpan> run in runs)
        {
            List<float> baselines = run.Where(IsWord).Select(static span => span.Bbox.Y).ToList();
            if (baselines.Count < 2) continue;
            multiWord++;
            if (baselines.Max() - baselines.Min() <= OcrSameBaselinePt) oneBaseline++;
        }
        return multiWord == 0 ? 0f : (float)oneBaseline / multiWord;
    }
}
