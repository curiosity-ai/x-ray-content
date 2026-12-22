// Ported from xberg-native-pdf `document/span_postprocess.rs`: `leading_accent_anchors`, `accent_anchors_from_chars`,
// `leading_glyph_overprints_next`, `leading_glyph_overprints_previous`, `fold_leading_mark_into_previous` and
// `apply_combining_mark_composition`.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.PdfOxide.Text;

/// <summary>
/// Joins a spacing accent (<c>´</c>, <c>¨</c>, <c>~</c>) with the letter it is printed over. An accent that opens a span
/// belongs to the letter after it, to the last letter of the span before it, or to neither: which one is read from where
/// the glyphs stand, so <c>~half</c> keeps its tilde.
/// </summary>
internal static class OxSpacingAccents
{
    // No line of a page holds more glyphs than this; past it the accents are judged by their advances alone.
    private const int MaxLineGlyphs = 4096;

    // Written out rather than asked of string.Normalize, which composes nothing under InvariantGlobalization and throws
    // on the lone surrogates a broken CMap can produce.
    private static readonly Dictionary<char, (string Letters, string Composed)> s_compositions = new()
    {
        ['\u0300'] = ("AEINOUWYaeinouwyÂÊÔÜâêôüĂăĒēŌōƠơƯưΑΕΗΙΟΥΩαεηιουωϊϋЕИеи", "ÀÈÌǸÒÙẀỲàèìǹòùẁỳẦỀỒǛầềồǜẰằḔḕṐṑỜờỪừᾺῈῊῚῸῪῺὰὲὴὶὸὺὼῒῢЀЍѐѝ"),
        ['\u0301'] = ("ACEGIKLMNOPRSUWYZacegiklmnoprsuwyzÂÅÆÇÊÏÔÕØÜâåæçêïôõøüĂăĒēŌōŨũƠơƯưΑΕΗΙΟΥΩαεηιουωϊϋϒГКгк", "ÁĆÉǴÍḰĹḾŃÓṔŔŚÚẂÝŹáćéǵíḱĺḿńóṕŕśúẃýźẤǺǼḈẾḮỐṌǾǗấǻǽḉếḯốṍǿǘẮắḖḗṒṓṸṹỚớỨứΆΈΉΊΌΎΏάέήίόύώΐΰϓЃЌѓќ"),
        ['\u0302'] = ("ACEGHIJOSUWYZaceghijosuwyz", "ÂĈÊĜĤÎĴÔŜÛŴŶẐâĉêĝĥîĵôŝûŵŷẑ"),
        ['\u0303'] = ("AEINOUVYaeinouvyÂÊÔâêôĂăƠơƯư", "ÃẼĨÑÕŨṼỸãẽĩñõũṽỹẪỄỖẫễỗẴẵỠỡỮữ"),
        ['\u0304'] = ("AEGIOUYaegiouyÄÆÕÖÜäæõöüǪǫȦȧȮȯΑΙΥαιυИУиу", "ĀĒḠĪŌŪȲāēḡīōūȳǞǢȬȪǕǟǣȭȫǖǬǭǠǡȰȱᾹῙῩᾱῑῡӢӮӣӯ"),
        ['\u0308'] = ("AEHIOUWXYaehiotuwxyÕõŪūΙΥιυϒІАЕЖЗИОУЧЫЭаежзиоучыэі", "ÄËḦÏÖÜẄẌŸäëḧïöẗüẅẍÿṎṏṺṻΪΫϊϋϔЇӒЁӜӞӤӦӰӴӸӬӓёӝӟӥӧӱӵӹӭї"),
        ['\u030A'] = ("AUauwy", "ÅŮåůẘẙ"),
        ['\u0327'] = ("CDEGHKLNRSTcdeghklnrstĆćĔĕ", "ÇḐȨĢḨĶĻŅŖŞŢçḑȩģḩķļņŗşţḈḉḜḝ"),
    };

    private readonly record struct Glyph(float X, float Width);

    /// <summary>Where the accent, the letter after it and the letter before it were drawn, if known.</summary>
    private readonly record struct Anchors(Glyph? Mark, Glyph? NextLetter, Glyph? PreviousLetter);

    public static List<OxTextSpan> Fold(List<OxTextSpan> spans, IReadOnlyList<OxTextChar> chars, Func<char, char?> combiningFor)
    {
        bool Opens(OxTextSpan s) => s.Text.Length >= 2 && char.IsLetter(s.Text[1]) && combiningFor(s.Text[0]) is not null;

        var anchors = spans.Exists(Opens) ? AnchorsOf(spans, chars, Opens) : new Dictionary<int, Anchors>();
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (!Opens(span)) continue;
            char combining = combiningFor(span.Text[0])!.Value;
            anchors.TryGetValue(i, out var where);
            if (i > 0 && OverprintsPrevious(spans[i - 1], span, where))
            {
                FoldIntoPrevious(spans[i - 1], span, combining, where);
                continue;
            }
            if (!OverprintsNext(span, where)) continue;

            string head = Compose(span.Text[1], combining);
            string text = head + span.Text[2..];
            if (HasAdvances(span))
            {
                // The accent's own advance goes with it: the letter keeps the width the letter had.
                span.CharWidths.RemoveAt(0);
                for (int k = 1; k < head.Length; k++) span.CharWidths.Insert(1, 0.0f);
            }
            span.Text = text;
            Moved(span);
        }

        // The accent alone in one span, its letter at the start of the next.
        for (int i = 0; i + 1 < spans.Count; i++)
        {
            var mark = spans[i];
            var next = spans[i + 1];
            if (mark.Text.Length != 1 || combiningFor(mark.Text[0]) is not char combining) continue;
            if (next.Text.Length == 0 || !char.IsLetter(next.Text[0])) continue;
            if (!(MathF.Abs(mark.Bbox.Y - next.Bbox.Y) < MathF.Max(mark.FontSize, next.FontSize) * 0.6f)
                || !(MathF.Abs(mark.Bbox.X - next.Bbox.X) <= 1.5f))
                continue;
            next.Text = Compose(next.Text[0], combining) + next.Text[1..];
            next.InferredSpaceOffsets.Clear();
            mark.Text = "";
            i++;
        }
        return spans.Where(s => s.Text.Length != 0).ToList();
    }

    private static Dictionary<int, Anchors> AnchorsOf(
        List<OxTextSpan> spans, IReadOnlyList<OxTextChar> chars, Predicate<OxTextSpan> opens)
    {
        var anchors = new Dictionary<int, Anchors>();
        var byY = chars.Where(c => float.IsFinite(c.OriginY)).OrderBy(c => c.OriginY).ToList();
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (!opens(span) || !IsHorizontal(span)) continue;
            float reach = MathF.Max(span.FontSize, 1.0f), band = 0.6f * reach;
            int low = FirstAt(byY, span.Bbox.Y - band), high = FirstAt(byY, MathF.BitIncrement(span.Bbox.Y + band));
            if (high - low > MaxLineGlyphs) continue;

            List<Glyph> Placed(char glyph, float near)
            {
                var found = new List<Glyph>();
                for (int k = low; k < high; k++)
                    if (byY[k].Char == glyph && byY[k].RotationDegrees == 0.0f && MathF.Abs(byY[k].OriginX - near) <= reach)
                        found.Add(new Glyph(byY[k].OriginX, byY[k].Bbox.Width));
                return found;
            }
            Glyph? Nearest(char glyph, float near)
            {
                Glyph? best = null;
                foreach (var g in Placed(glyph, near))
                    if (best is not { } b || MathF.Abs(g.X - near) < MathF.Abs(b.X - near)) best = g;
                return best;
            }

            var previous = i > 0 ? spans[i - 1] : null;
            Glyph? previousLetter = previous is { Text.Length: > 0 } && HasAdvances(previous)
                ? Nearest(previous.Text[^1], previous.Bbox.Right - previous.CharWidths[^1])
                : null;
            var mark = Nearest(span.Text[0], span.Bbox.X);
            float previousRight = previous is not null && MathF.Abs(previous.Bbox.Y - span.Bbox.Y) < band
                ? previous.Bbox.Right - 0.02f * reach
                : float.NegativeInfinity;

            // The copy of the letter under the accent's middle, else the leftmost one.
            Glyph? next = null;
            bool under = false;
            foreach (var g in Placed(span.Text[1], mark?.X ?? span.Bbox.X))
            {
                if (!(g.X >= previousRight)) continue;
                bool holds = mark is { } m && g.X <= m.X + 0.5f * m.Width && m.X + 0.5f * m.Width <= g.X + g.Width;
                if (next is null || (holds && !under) || (!under && g.X < next.Value.X)) next = g;
                under |= holds;
            }
            anchors[i] = new Anchors(mark, next, previousLetter);
        }
        return anchors;
    }

    private static int FirstAt(List<OxTextChar> byY, float y)
    {
        int lo = 0, hi = byY.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (byY[mid].OriginY < y) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static string Compose(char letter, char combining)
    {
        int at = s_compositions.TryGetValue(combining, out var row) ? row.Letters.IndexOf(letter) : -1;
        return at >= 0 ? row.Composed[at].ToString() : string.Concat(letter.ToString(), combining.ToString());
    }

    private static bool IsHorizontal(OxTextSpan s) => s.RotationDegrees == 0.0f && s.Wmode == 0;

    private static bool HasAdvances(OxTextSpan s) => s.Text.Length > 0 && s.CharWidths.Count == s.Text.Length;

    private static bool CentredOver(Glyph mark, Glyph letter, float fontSize)
    {
        float tolerance = 0.02f * MathF.Max(fontSize, 1.0f), centre = mark.X + 0.5f * MathF.Max(mark.Width, 0.0f);
        return letter.Width > 0.0f && centre >= letter.X - tolerance && centre <= letter.X + letter.Width + tolerance;
    }

    private static bool OverprintsNext(OxTextSpan span, Anchors where)
    {
        if (!IsHorizontal(span)) return false;
        if (where.Mark is { } mark && where.NextLetter is { } letter) return CentredOver(mark, letter, span.FontSize);

        // Without positions the advances decide: the pen came back after the accent, or the box is narrower than the
        // glyphs in it. An ASCII `~` or `^` is text far more often than an accent and needs the first.
        bool ascii = char.IsAscii(span.Text[0]);
        if (!HasAdvances(span)) return !ascii;
        float tolerance = 0.02f * MathF.Max(span.FontSize, 1.0f), advance = span.CharWidths[0], total = span.CharWidths.Sum();
        bool penTakenBack = advance <= tolerance;
        return ascii
            ? penTakenBack && span.Bbox.Width - total <= tolerance
            : penTakenBack || total - span.Bbox.Width >= 0.5f * advance;
    }

    private static bool OverprintsPrevious(OxTextSpan previous, OxTextSpan span, Anchors where)
    {
        if (!IsHorizontal(previous) || !IsHorizontal(span) || !HasAdvances(previous) || !HasAdvances(span)) return false;
        if (!(MathF.Abs(previous.Bbox.Y - span.Bbox.Y) < MathF.Max(previous.FontSize, span.FontSize) * 0.6f)) return false;
        if (!char.IsLetter(previous.Text[^1])) return false;
        float advance = previous.CharWidths[^1];
        var mark = where.Mark ?? new Glyph(span.Bbox.X, span.CharWidths[0]);
        var letter = where.PreviousLetter ?? new Glyph(previous.Bbox.Right - advance, advance);
        float tolerance = 0.02f * MathF.Max(span.FontSize, 1.0f);
        return (mark.Width > tolerance || mark.X < letter.X + letter.Width - tolerance)
            && CentredOver(mark, letter, span.FontSize);
    }

    private static void FoldIntoPrevious(OxTextSpan previous, OxTextSpan span, char combining, Anchors where)
    {
        string letter = Compose(previous.Text[^1], combining);
        previous.Text = previous.Text[..^1] + letter;
        for (int k = 1; k < letter.Length; k++) previous.CharWidths.Add(0.0f);
        Moved(previous);

        float advance = span.CharWidths[0], right = span.Bbox.Right;
        span.CharWidths.RemoveAt(0);
        span.Text = span.Text[1..];
        Moved(span);
        float previousRight = previous.Bbox.Right - 0.02f * MathF.Max(span.FontSize, 1.0f);
        float x = where.NextLetter is { } next && next.X >= previousRight ? next.X : span.Bbox.X + advance;
        x = MathF.Min(x, right);
        span.Bbox = new OxRect(x, span.Bbox.Y, right - x, span.Bbox.Height);
    }

    /// <summary>The text changed under its offsets.</summary>
    private static void Moved(OxTextSpan span)
    {
        span.InferredSpaceOffsets.Clear();
        span.CharXOffsets.Clear();
    }
}
